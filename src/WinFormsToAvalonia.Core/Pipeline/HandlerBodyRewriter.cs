using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WinFormsToAvalonia.Core.Emission;
using WinFormsToAvalonia.Core.Mapping;
using WinFormsToAvalonia.Core.Model;
using WinFormsToAvalonia.Core.Parsing;
using WinFormsToAvalonia.Core.Semantics;

namespace WinFormsToAvalonia.Core.Pipeline;

/// <summary>
/// Translates the statements of one WinForms event handler into real Avalonia code.
/// </summary>
/// <remarks>
/// <para>
/// The rule is the project's usual one, applied a statement at a time: emit real code only for
/// shapes that are <em>provably</em> equivalent, and leave everything else in the comment block
/// it lives in today. That is why this recognizes a small, closed set of statement forms rather
/// than attempting general WinForms-to-Avalonia expression translation.
/// </para>
/// <para>
/// Migration stops at the <b>first</b> statement it cannot translate, and everything from there
/// on stays commented. Translating statement 1 and 3 while silently dropping statement 2 would
/// produce a method that looks migrated but quietly skips work; a prefix, by contrast, is a
/// faithful partial execution of the original, and <c>MigrationTodo.NotMigrated</c> still fires
/// to say the handler is unfinished.
/// </para>
/// <para>
/// Two targets, because the same body means different things in the two places a handler can
/// land: in a View, <c>this.counterLabel.Text</c> is still a control property (<c>x:Name</c>
/// generates the field); in a ViewModel there is no control at all, and the same expression is
/// the generated [ObservableProperty] the plan bound to it.
/// </para>
/// </remarks>
public sealed partial class HandlerBodyRewriter
{
    /// <summary>
    /// The WinForms name a handler body's <paramref name="member"/> stands for on
    /// <paramref name="control"/>: itself on a WinForms control; on a vendor control, only what its
    /// catalog entry proved to have the same type on both sides - anything else refuses.
    /// </summary>
    internal static bool VendorCanonicalMember(ControlModel control, string member, out string canonical)
    {
        canonical = member;
        return control.VendorMembers is null || control.VendorMembers.TryGetValue(member, out canonical!);
    }

    /// <summary>
    /// Types whose static members are plain .NET and compile unchanged in an Avalonia project.
    /// A conservative list on purpose: an unrecognized receiver stops the migration rather than
    /// risking a WinForms API that does not exist any more.
    /// </summary>
    private static readonly HashSet<string> SafeStaticReceivers = new(StringComparer.Ordinal)
    {
        "int", "Int32", "long", "Int64", "short", "Int16", "byte", "Byte",
        "double", "Double", "float", "Single", "decimal", "Decimal",
        "bool", "Boolean", "char", "Char", "string", "String",
        "Math", "Convert", "DateTime", "DateTimeOffset", "TimeSpan", "Guid", "Environment",

        // System.Threading: `Thread.Sleep` blocks the UI thread in Avalonia exactly as it did in
        // WinForms. Faithful, which is this converter's bar - not wise, which is not.
        "Thread",

        // System.IO: plain .NET, and exactly what a file-dialog handler reaches for next.
        "File", "Directory", "Path",
    };

    /// <summary>
    /// Enum types both frameworks declare, member for member, under the same name - so a value
    /// of one can be written through untranslated.
    /// </summary>
    /// <remarks>
    /// Only the members that exist on <em>both</em> sides are listed. WinForms'
    /// <c>DragDropEffects</c> also has <c>Scroll</c> and <c>All</c>, which Avalonia does not, and
    /// emitting one of those would be a compile error in the generated project rather than a
    /// wrong-but-compiling translation.
    /// </remarks>
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> PassThroughEnums =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["DragDropEffects"] = new HashSet<string>(StringComparer.Ordinal) { "None", "Copy", "Move", "Link" },
        };

    /// <summary>
    /// The drag payload formats both frameworks name, across Avalonia 12's rework of them:
    /// <c>DataFormats.FileDrop</c> is <c>DataFormat.File</c>, and the class lost its plural.
    /// Kept here rather than in a Mapping table because exactly one call shape consults it.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> DataFormatNames =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["FileDrop"] = "File",
            ["Text"] = "Text",
        };

    private readonly ControlMappingRegistry _controlMappings;

    public HandlerBodyRewriter(ControlMappingRegistry controlMappings)
    {
        _controlMappings = controlMappings;
    }

    /// <summary>The project's string resources a body may read - see <see cref="ProjectStringResources"/>.</summary>
    public ProjectStringResources ProjectStrings { get; init; } = ProjectStringResources.None;

    /// <summary>The project's settings a body may use - see <see cref="ProjectSettingsAccess"/>.</summary>
    public ProjectSettingsAccess ProjectSettings { get; init; } = ProjectSettingsAccess.None;

    /// <summary>
    /// Rewrites for a View's code-behind, where the controls still exist as fields.
    /// </summary>
    /// <param name="methodName">The method as the source names it, so the body can be bound in <see cref="ViewRewriteContext.Semantics"/>.</param>
    public RewrittenBody RewriteForView(
        string body,
        FormModel formModel,
        ViewRewriteContext context,
        HandlerSignature? signature = null,
        string? methodName = null) =>
        Rewrite(
            body,
            CreateViewTarget(formModel, signature ?? HandlerSignature.None, context),
            context.Semantics is { } semantics && methodName is not null ? new SemanticRequest(semantics, methodName, IsHandler: true) : null);

    /// <summary>
    /// <see cref="RewriteForView(string, FormModel, ViewRewriteContext, HandlerSignature?, string?)"/>
    /// with the context spelled out - what a test that cares about one or two of them writes.
    /// </summary>
    public RewrittenBody RewriteForView(
        string body,
        FormModel formModel,
        ViewNavigationContext? navigation = null,
        HandlerSignature? signature = null,
        IReadOnlySet<string>? dispatcherTimerFields = null,
        IReadOnlySet<string>? componentFields = null,
        IReadOnlyDictionary<string, HelperCallInfo>? promotedHelpers = null,
        IReadOnlySet<string>? promotedFields = null,
        IReadOnlyDictionary<string, IReadOnlyList<ViewPropertyInfo>>? viewProperties = null,
        IReadOnlySet<string>? trayIconFields = null,
        IReadOnlyList<DataSourceBindingPlan>? dataSourceBindings = null,
        IReadOnlyList<ListViewRowsPlan>? listViewRows = null,
        IReadOnlyList<CheckedListPlan>? checkedLists = null,
        SemanticClassScope? semantics = null,
        string? methodName = null)
    {
        var empty = new ViewRewriteContext();
        return RewriteForView(
            body,
            formModel,
            new ViewRewriteContext
            {
                Navigation = navigation ?? empty.Navigation,
                DispatcherTimerFields = dispatcherTimerFields ?? empty.DispatcherTimerFields,
                ComponentFields = componentFields ?? empty.ComponentFields,
                PromotedHelpers = promotedHelpers ?? empty.PromotedHelpers,
                PromotedFields = promotedFields ?? empty.PromotedFields,
                ViewProperties = viewProperties ?? empty.ViewProperties,
                TrayIconFields = trayIconFields ?? empty.TrayIconFields,
                DataSourceBindings = dataSourceBindings ?? empty.DataSourceBindings,
                ListViewRows = listViewRows ?? empty.ListViewRows,
                CheckedLists = checkedLists ?? empty.CheckedLists,
                Semantics = semantics,
            },
            signature,
            methodName);
    }

    /// <summary>
    /// Rewrites the body of a code-behind <em>helper</em> method, against the same View the
    /// handlers see - its parameters seeded as ordinary locals, and no sender/EventArgs, which a
    /// helper does not have.
    /// </summary>
    /// <remarks>
    /// The caller decides what to do with a partial result, and the answer is always "nothing":
    /// see <c>FormMigrationPlanner.PlanHelpers</c>. The prefix rule that makes a partly-migrated
    /// *handler* honest does not carry over to a helper, because the un-migrated remainder would
    /// end up nowhere near the call site.
    /// </remarks>
    public RewrittenBody RewriteForHelper(
        HelperMethodSignature signature,
        FormModel formModel,
        ViewRewriteContext context,
        string? methodName = null)
    {
        var target = CreateViewTarget(formModel, HandlerSignature.None, context);

        foreach (var parameterName in signature.ParameterNames)
        {
            target.Locals.Declare(parameterName, LocalKind.Value);
        }

        return Rewrite(
            signature.BodyText,
            target,
            context.Semantics is { } semantics && methodName is not null ? new SemanticRequest(semantics, methodName, IsHandler: false) : null);
    }

    private ViewTarget CreateViewTarget(FormModel formModel, HandlerSignature signature, ViewRewriteContext context) =>
        new(
            formModel,
            _controlMappings,
            context.Navigation,
            signature,
            context.DispatcherTimerFields,
            context.ComponentFields,
            context.PromotedHelpers,
            context.PromotedFields,
            context.ViewProperties,
            context.TrayIconFields,
            context.DataSourceBindings,
            context.ListViewRows,
            context.CheckedLists);

    /// <summary>
    /// Rewrites for a promoted [RelayCommand], where every control property the body may touch
    /// has already been proved bindable and planned as an [ObservableProperty].
    /// </summary>
    public RewrittenBody RewriteForViewModel(
        string body,
        FormModel formModel,
        IReadOnlyList<BoundPropertyPlan> boundProperties,
        IReadOnlyDictionary<string, HelperCallInfo>? promotedHelpers = null) =>
        Rewrite(body, new ViewModelTarget(
            boundProperties, formModel, promotedHelpers ?? new Dictionary<string, HelperCallInfo>(StringComparer.Ordinal)));

    /// <summary>
    /// A helper method's body against a ViewModel - the shape needed when a promoted command
    /// calls it, since the helper has to move there too.
    /// </summary>
    public RewrittenBody RewriteForViewModelHelper(
        HelperMethodSignature signature,
        FormModel formModel,
        IReadOnlyList<BoundPropertyPlan> boundProperties,
        IReadOnlyDictionary<string, HelperCallInfo> promotedHelpers)
    {
        var target = new ViewModelTarget(boundProperties, formModel, promotedHelpers);

        foreach (var parameterName in signature.ParameterNames)
        {
            target.Locals.Declare(parameterName, LocalKind.Value);
        }

        return Rewrite(signature.BodyText, target);
    }

    /// <summary>
    /// Translates a single *expression* against a ViewModel's properties - what a derived
    /// <c>CanExecute</c> guard needs, since it is a condition rather than a statement.
    /// </summary>
    public static bool TryRewriteConditionForViewModel(
        string expressionText,
        FormModel formModel,
        IReadOnlyList<BoundPropertyPlan> boundProperties,
        out string rewritten)
    {
        var expression = SyntaxFactory.ParseExpression(expressionText);

        if (expression.ContainsDiagnostics)
        {
            rewritten = "";
            return false;
        }

        return TryRewriteExpression(
            expression,
            new ViewModelTarget(boundProperties, formModel, new Dictionary<string, HelperCallInfo>(StringComparer.Ordinal)),
            out rewritten);
    }

    /// <summary>Which method a body belongs to, so it can be bound - see <see cref="SemanticClassScope.BindBody"/>.</summary>
    private sealed record SemanticRequest(SemanticClassScope Scope, string MethodName, bool IsHandler);

    private RewrittenBody Rewrite(string body, IRewriteTarget target, SemanticRequest? semantics = null)
    {
        target.ProjectStrings = ProjectStrings;
        target.ProjectSettings = ProjectSettings;
        return RewriteCore(body, target, semantics);
    }

    private static RewrittenBody RewriteCore(string body, IRewriteTarget target, SemanticRequest? semantics = null)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return RewrittenBody.NothingMigrated(body);
        }

        // The stored body is dedented and brace-stripped, so it parses as a block once wrapped.
        if (BodyBlock.Parse(body) is not BlockSyntax block
            || block.ContainsDiagnostics)
        {
            return RewrittenBody.NothingMigrated(body);
        }

        // Bound in the original method's context, the copy can be asked what its code *means* -
        // which is what lets a statement that touches no WinForms API come across verbatim
        // instead of being refused for the names it uses (see TryPassThroughStatement).
        if (semantics?.Scope.BindBody(semantics.MethodName, block, semantics.IsHandler) is { } bound)
        {
            block = bound.Block;
            target.Semantics = bound;
        }

        var statements = block.Statements;

        // The confirm-on-close handler is a whole-body shape rather than a sequence of
        // statements, so it is matched before the loop that would otherwise refuse it.
        if (TryMatchCloseConfirmation(body, block, statements, target, out var confirmation))
        {
            return confirmation;
        }

        var migrated = new List<string>();
        var usings = new HashSet<string>(StringComparer.Ordinal);
        var fallbackKeys = new HashSet<string>(StringComparer.Ordinal);
        var requiresAsync = false;

        // A trailing `DialogResult = ...;` is how a hand-written dialog closes itself, and it is
        // one Avalonia statement even when the original spelled it as two. Matched off the end of
        // the body before the loop, so the loop never sees those statements at all.
        var hasDialogResultTail = TryMatchDialogResultTail(statements, target, out var tailCount, out var tailText);
        var translatableCount = statements.Count - (hasDialogResultTail ? tailCount : 0);

        var migratedCount = 0;

        // What each migrated statement recorded, and the requirements as they stood before it -
        // kept per statement so the trailing-local trim below can give back exactly what the
        // statements it drops had asked for.
        var perStatement = new List<(RewrittenStatement Rewritten, RewriteCheckpoint Before)>();

        // Which statement recorded each dialog seed still waiting for the call that spends it.
        var unspentSeedOrigins = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < translatableCount; i++)
        {
            var snapshot = target.Checkpoint();

            // A guard clause is matched off the body rather than through the statement grammar,
            // for the same reason the DialogResult tail above is: what it does - leave a value in
            // scope for everything after it - is a property of being at the top level, and the
            // grammar has no way to say that.
            if (!TryRewriteDialogGuard(statements[i], target, out var rewritten)
                && !TryRewriteStatement(statements[i], target, out rewritten))
            {
                // Undo anything a half-translated expression recorded, or the method could end up
                // `async` with nothing to await.
                target.Rollback(snapshot);
                break;
            }

            // An `async` statement in a handler whose result is read the moment it returns would
            // compile and quietly do nothing. Undone like any other untranslatable statement, so
            // the prefix before it still comes across.
            if (!target.AllowsAsync && (rewritten.RequiresAsync || target.Requirements.RequiresAsync))
            {
                target.Rollback(snapshot);
                break;
            }

            foreach (var field in target.DialogSeeds.Keys.Where(k => !snapshot.DialogSeeds.Any(e => e.Key == k)))
            {
                unspentSeedOrigins[field] = i;
            }

            foreach (var field in unspentSeedOrigins.Keys.Where(k => !target.DialogSeeds.ContainsKey(k)).ToList())
            {
                unspentSeedOrigins.Remove(field);
            }

            migrated.Add(rewritten.Text);
            perStatement.Add((rewritten, snapshot));
            migratedCount++;
        }

        // An absorbed seed emitted nothing: only the dialog call that takes it as an argument carries
        // it. One that no translated call spent - the call is past the end of the prefix, or the
        // handler never opens the dialog - would vanish from the code *and* from the remainder,
        // which starts after it. So the prefix ends at the first such seed instead, and the
        // assignment stays visible in the TODO with everything after it.
        if (unspentSeedOrigins.Count > 0)
        {
            var cut = unspentSeedOrigins.Values.Min();
            target.Rollback(perStatement[cut].Before);
            migrated.RemoveRange(cut, migrated.Count - cut);
            perStatement.RemoveRange(cut, perStatement.Count - cut);
            migratedCount = cut;
        }

        // The tail closes the window, so it may only follow a *complete* prefix: appending it to
        // a partial one would close the dialog before the work the un-migrated statements
        // represent had a chance to be written in.
        if (hasDialogResultTail && migratedCount == translatableCount)
        {
            migrated.Add(tailText);
            migratedCount = statements.Count;
        }

        // A local left at the very end of a *partial* prefix can have no user: the statements that
        // would have used it are exactly the ones that did not translate. Dropping it keeps the
        // generated method free of dead declarations - and of CS0219, which a constant
        // initializer would raise in a project that builds warning-free.
        //
        // What a dropped declaration *recorded* has to go with it: `var r = MessageBox.Show(...)`
        // made the method async and pulled in a template, and left behind that was an `async`
        // method with nothing to await - CS1998 in a project that has to build warning-free.
        if (migratedCount < statements.Count)
        {
            while (migratedCount > 0 && statements[migratedCount - 1] is LocalDeclarationStatementSyntax)
            {
                migratedCount--;
                migrated.RemoveAt(migrated.Count - 1);
                target.Rollback(perStatement[migratedCount].Before);
                perStatement.RemoveAt(migratedCount);
            }
        }

        foreach (var (rewritten, _) in perStatement)
        {
            usings.UnionWith(rewritten.RequiredUsings);
            fallbackKeys.UnionWith(rewritten.RequiredFallbackKeys);
            requiresAsync |= rewritten.RequiresAsync;
        }

        if (migratedCount == 0)
        {
            return RewrittenBody.NothingMigrated(body, statements.Count);
        }

        // The untouched suffix, taken verbatim from the original text rather than from the
        // syntax tree, so comments and formatting inside it survive exactly as before.
        var remaining = migratedCount == statements.Count
            ? ""
            : RemainingText(body, block, statements[migratedCount]);

        usings.UnionWith(target.Requirements.RequiredUsings);
        fallbackKeys.UnionWith(target.Requirements.RequiredFallbackKeys);
        requiresAsync |= target.Requirements.RequiresAsync;

        return new RewrittenBody(
            // A statement can be *absorbed* rather than translated - `var b = (Button)sender;`
            // only renames a control this View already has a field for, and emits nothing. It is
            // carried through the loop as an empty entry so the list stays aligned with the
            // statements (the trailing-local trim above indexes into both), and dropped here.
            [.. migrated.Where(text => text.Length > 0)],
            remaining, statements.Count, usings, fallbackKeys, requiresAsync,
            target.Requirements.InlinedDialogFields)
        {
            UsesSemanticPassThrough = target.Requirements.UsedPassThrough,
        };
    }

    /// <summary>The field name the close-confirmation template declares and reads.</summary>
    internal const string CloseGuardFieldName = "w2aForceClose";

    /// <summary>
    /// The generated View's typed field for its own ViewModel, for the handlers that populate a
    /// ViewModel collection. Named here rather than in the emitter for the same reason
    /// <see cref="CloseGuardFieldName"/> is: the rewriter writes the reference, the emitter writes
    /// the declaration, and one of them has to own the spelling.
    /// </summary>
    internal const string ViewModelFieldName = "w2aViewModel";

    /// <summary>
    /// <c>e.Cancel = MessageBox.Show(..., YesNo) == DialogResult.No;</c> - the canonical WinForms
    /// confirm-on-close - rewritten into the Avalonia shape for it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the one place the converter restructures a handler instead of translating it
    /// statement by statement, and it does so because there is no statement-level answer: Avalonia
    /// reads <c>e.Cancel</c> when the synchronous part of the handler returns - that is, at the
    /// first <c>await</c> - and there is no synchronous message box to ask before then. So the
    /// close is cancelled, the answer awaited, and on "yes" the window closed again from code,
    /// guarded by a field so the second pass falls straight through.
    /// </para>
    /// <para>
    /// What that changes is *when* the window closes - one turn of the loop later. What it does
    /// not change is anything else, and the shape is narrow enough to say so: the guard returns
    /// immediately on the second pass, so the statements around the confirmation still run exactly
    /// once per close attempt, in their original order, whether the user confirms or cancels.
    /// </para>
    /// <para>
    /// Recognised: any prefix of statements that translate without awaiting, then
    /// <c>e.Cancel = &lt;expr&gt;</c> - bare or as the single statement of an <c>if</c> with no
    /// <c>else</c> - whose expression translates and does await, then any tail that translates
    /// without awaiting. Anything else is not this shape and keeps refusing, which is what the
    /// narrowness buys: a handler that merely happens to await stays a comment rather than being
    /// restructured into something it never said.
    /// </para>
    /// </remarks>
    private static bool TryMatchCloseConfirmation(
        string body,
        BlockSyntax block,
        SyntaxList<StatementSyntax> statements,
        IRewriteTarget target,
        out RewrittenBody rewritten)
    {
        rewritten = null!;

        // Only where turning the handler async is what blocked it in the first place.
        if (target.AllowsAsync || statements.Count == 0)
        {
            return false;
        }

        var snapshot = target.Checkpoint();
        var usings = new HashSet<string>(StringComparer.Ordinal);
        var fallbackKeys = new HashSet<string>(StringComparer.Ordinal);

        // The confirmation is whichever statement is a cancel assignment; everything before it is
        // the prefix and everything after the tail.
        var index = 0;
        while (index < statements.Count && !IsCancelAssignment(statements[index], target))
        {
            index++;
        }

        if (index == statements.Count
            || !TryTranslatePlainStatements(statements.Take(index), target, usings, fallbackKeys, out var prefix))
        {
            target.Rollback(snapshot);
            return false;
        }

        var (condition, assignment) = statements[index] switch
        {
            IfStatementSyntax { Else: null, Statement: var branch } ifStatement
                => (ifStatement.Condition, SingleStatementOf(branch)),
            var plain => (null, plain),
        };

        if (assignment is not ExpressionStatementSyntax
            {
                Expression: AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax cancelTarget } cancel,
            }
            || !target.TryResolveEventArgsParameter(
                cancelTarget.Expression, "WindowClosingEventArgs", out var argsParameterName))
        {
            target.Rollback(snapshot);
            return false;
        }

        var conditionText = "";
        if (condition is not null && !TryRewriteExpression(condition, target, out conditionText))
        {
            target.Rollback(snapshot);
            return false;
        }

        var beforeCancel = target.Checkpoint();
        if (!TryRewriteExpression(cancel.Right, target, out var cancelText)
            || !target.Requirements.RequiresAsync)
        {
            // Nothing awaited: the ordinary statement loop handles this body perfectly well, and
            // restructuring it would only add a guard field nobody needs.
            target.Rollback(snapshot);
            return false;
        }

        _ = beforeCancel;

        // The tail runs on every close attempt, on both paths - so a statement in it that cannot
        // be translated does not take the whole shape with it. It goes into a local function that
        // both paths call, which is the only arrangement where a human fixing it fixes both.
        var tail = TranslatePrefix(
            statements.Skip(index + 1).ToList(), target, usings, fallbackKeys, out var firstUntranslated);

        var remainder = firstUntranslated is null
            ? null
            : new BodyRemainder(RemainderFunctionName, tail);
        var remainingBody = firstUntranslated is null ? "" : RemainingText(body, block, firstUntranslated);
        var tailStatements = remainder is null ? tail : [$"{RemainderFunctionName}();"];

        usings.UnionWith(target.Requirements.RequiredUsings);
        fallbackKeys.UnionWith(target.Requirements.RequiredFallbackKeys);

        var confirmationBody = new List<string>
        {
            $"// The confirmation was synchronous in WinForms. Avalonia reads e.Cancel when this",
            $"// method first awaits, so the close is cancelled, the answer awaited, and the window",
            $"// closed again from code - one turn of the loop later, and only if you said yes.",
            $"if ({CloseGuardFieldName})",
            "{",
            "    return;",
            "}",
            "",
        };

        confirmationBody.AddRange(prefix);

        var confirmed = new List<string>
        {
            $"{argsParameterName}.Cancel = true;",
            $"var w2aClosing = {Negate(cancelText)};",
        };
        confirmed.AddRange(tailStatements);
        confirmed.Add("if (w2aClosing)");
        confirmed.Add("{");
        confirmed.Add($"    {CloseGuardFieldName} = true;");
        confirmed.Add($"    {target.WindowMemberPrefix}Close();");
        confirmed.Add("}");

        if (condition is null)
        {
            confirmationBody.AddRange(confirmed);
        }
        else
        {
            confirmationBody.Add($"if ({conditionText})");
            confirmationBody.Add("{");
            confirmationBody.AddRange(confirmed.Select(line => "    " + line));
            confirmationBody.Add("");
            confirmationBody.Add("    return;");
            confirmationBody.Add("}");
            confirmationBody.Add("");
            confirmationBody.AddRange(tailStatements);
        }

        // One entry standing for the whole body, so the emitter indents it as the block it is -
        // and an explicit count, since the original's statements all came across.
        rewritten = new RewrittenBody(
            [string.Join("\n", confirmationBody)],
            remainingBody,
            statements.Count,
            usings,
            fallbackKeys,
            RequiresAsync: true,
            RequiresCloseGuard: true,
            // Everything the original said came across - what is left is inside the local
            // function, not a suffix the loop stopped before.
            MigratedStatementCountOverride: statements.Count,
            Remainder: remainder);
        return true;
    }

    /// <summary>
    /// The translated cancel expression says whether to *stay*; the template needs whether to
    /// close. An expression that is already a negation loses it rather than gaining a second one.
    /// </summary>
    private static string Negate(string expression) =>
        SyntaxFactory.ParseExpression(expression) is PrefixUnaryExpressionSyntax
        {
            RawKind: (int)SyntaxKind.LogicalNotExpression,
            Operand: var operand,
        }
            ? operand.ToString()
            : $"!({expression})";

    /// <summary>`e.Cancel = ...` on the handler's own EventArgs parameter.</summary>
    private static bool IsCancelAssignment(StatementSyntax statement, IRewriteTarget target)
    {
        var inner = statement switch
        {
            IfStatementSyntax { Else: null, Statement: var branch } => SingleStatementOf(branch),
            var plain => plain,
        };

        return inner is ExpressionStatementSyntax
            {
                Expression: AssignmentExpressionSyntax
                {
                    RawKind: (int)SyntaxKind.SimpleAssignmentExpression,
                    Left: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Cancel" } left,
                },
            }
            && target.TryResolveEventArgsParameter(left.Expression, "WindowClosingEventArgs", out _);
    }

    private static StatementSyntax? SingleStatementOf(StatementSyntax statement) =>
        statement switch
        {
            BlockSyntax { Statements: [var only] } => only,
            BlockSyntax => null,
            var single => single,
        };

    /// <summary>The local function a close confirmation's un-migrated tail lives in.</summary>
    /// <remarks>
    /// Prefixed like every other name this conversion invents, so it cannot collide with anything
    /// the original body declared.
    /// </remarks>
    private const string RemainderFunctionName = "w2aRemaining";

    /// <summary>
    /// Translates as far as it can and says where it stopped - the ordinary prefix rule, applied
    /// to the tail of a close confirmation rather than to a whole body.
    /// </summary>
    private static List<string> TranslatePrefix(
        IReadOnlyList<StatementSyntax> statements,
        IRewriteTarget target,
        HashSet<string> usings,
        HashSet<string> fallbackKeys,
        out StatementSyntax? firstUntranslated)
    {
        var translated = new List<string>();
        firstUntranslated = null;

        foreach (var statement in statements)
        {
            // As in TryTranslatePlainStatements: what matters is whether *this* statement awaits,
            // which is the difference across it - the confirmation has already set the flag.
            var snapshot = target.Checkpoint();
            var wasAsync = target.Requirements.RequiresAsync;
            if (!TryRewriteStatement(statement, target, out var rewritten)
                || rewritten.RequiresAsync
                || (target.Requirements.RequiresAsync && !wasAsync))
            {
                target.Rollback(snapshot);
                firstUntranslated = statement;
                return translated;
            }

            usings.UnionWith(rewritten.RequiredUsings);
            fallbackKeys.UnionWith(rewritten.RequiredFallbackKeys);
            if (rewritten.Text.Length > 0)
            {
                translated.Add(rewritten.Text);
            }
        }

        return translated;
    }

    /// <summary>
    /// Statements that translate and do <em>not</em> await - what may sit either side of the
    /// confirmation without changing when anything happens.
    /// </summary>
    private static bool TryTranslatePlainStatements(
        IEnumerable<StatementSyntax> statements,
        IRewriteTarget target,
        HashSet<string> usings,
        HashSet<string> fallbackKeys,
        out List<string> translated)
    {
        translated = [];

        foreach (var statement in statements)
        {
            // Requirements accumulate across the whole body, so "did *this* statement await?" is
            // the difference across it - not the flag's absolute value, which the confirmation
            // itself has already set by the time the tail is translated.
            var snapshot = target.Checkpoint();
            var wasAsync = target.Requirements.RequiresAsync;
            if (!TryRewriteStatement(statement, target, out var rewritten)
                || rewritten.RequiresAsync
                || (target.Requirements.RequiresAsync && !wasAsync))
            {
                target.Rollback(snapshot);
                return false;
            }

            usings.UnionWith(rewritten.RequiredUsings);
            fallbackKeys.UnionWith(rewritten.RequiredFallbackKeys);
            if (rewritten.Text.Length > 0)
            {
                translated.Add(rewritten.Text);
            }
        }

        return true;
    }

    /// <summary>
    /// The WinForms way a hand-written dialog reports its outcome: <c>DialogResult =
    /// DialogResult.OK;</c>, on its own or followed by <c>Close();</c>. Both spellings become the
    /// single <c>Close(true)</c> the caller's <c>ShowDialog&lt;bool&gt;</c> is waiting for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Matching the <em>pair</em> is what makes this correct rather than convenient. Translated
    /// one statement at a time, the trailing <c>Close();</c> would come out as a bare
    /// <c>Close()</c> - which in Avalonia closes the window with <c>default(bool)</c> and so
    /// overwrites the result the line above had just set. The two statements are one act.
    /// </para>
    /// <para>
    /// Only at the very end of the body. In WinForms, assigning <c>DialogResult</c> on a modal
    /// form closes it but the handler keeps running; Avalonia's <c>Close</c> is the last thing
    /// that happens. Where the original has more to do afterwards those two are not equivalent,
    /// so the assignment simply fails to translate and the prefix stops there.
    /// </para>
    /// </remarks>
    private static bool TryMatchDialogResultTail(
        SyntaxList<StatementSyntax> statements, IRewriteTarget target, out int tailCount, out string tailText)
    {
        tailCount = 0;
        tailText = "";

        // A ViewModel has no window to close, and a converted UserControl cannot reach one.
        if (!target.AllowsWindowApis || !target.ReachesWindow || statements.Count == 0)
        {
            return false;
        }

        var index = statements.Count - 1;
        var closeStatements = 0;

        if (IsBareClose(statements[index]))
        {
            index--;
            closeStatements = 1;
        }

        if (index < 0
            || statements[index] is not ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment }
            || !assignment.OperatorToken.IsKind(SyntaxKind.EqualsToken)
            || !IsFormDialogResult(assignment.Left)
            || assignment.Right is not MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.ValueText: "DialogResult" },
                Name.Identifier.ValueText: var resultName,
            }
            || !DialogResultCatalog.TryGetBool(resultName, out var accepted))
        {
            return false;
        }

        tailCount = 1 + closeStatements;
        tailText = $"{target.WindowMemberPrefix}Close({(accepted ? "true" : "false")});";
        return true;
    }

    /// <summary>The form's own <c>DialogResult</c> property, written bare or through `this`.</summary>
    private static bool IsFormDialogResult(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax { Identifier.ValueText: "DialogResult" } => true,
        MemberAccessExpressionSyntax
        {
            Expression: ThisExpressionSyntax,
            Name.Identifier.ValueText: "DialogResult",
        } => true,
        _ => false,
    };

    /// <summary>`Close();` / `this.Close();` with no arguments - the form closing itself.</summary>
    private static bool IsBareClose(StatementSyntax statement) =>
        statement is ExpressionStatementSyntax
        {
            Expression: InvocationExpressionSyntax
            {
                ArgumentList.Arguments.Count: 0,
                Expression: IdentifierNameSyntax { Identifier.ValueText: "Close" }
                    or MemberAccessExpressionSyntax
                    {
                        Expression: ThisExpressionSyntax,
                        Name.Identifier.ValueText: "Close",
                    },
            },
        };

    /// <summary>The original body text from the first un-migrated statement onwards.</summary>
    private static string RemainingText(string body, BlockSyntax block, StatementSyntax firstRemaining)
    {
        // BodyBlock.Parse put its prefix before the body, so a span offset in the block maps back
        // to the body by subtracting it - measured from the block's own start, since a bound block
        // sits inside a replica of the whole method.
        var start = firstRemaining.SpanStart - block.SpanStart - BodyBlock.Prefix.Length;

        return start >= 0 && start < body.Length ? body[start..].TrimEnd() : body;
    }

    private static bool TryRewriteStatement(StatementSyntax statement, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        var snapshot = target.Checkpoint();
        if (TryRewriteStatementCore(statement, target, out rewritten))
        {
            return true;
        }

        target.Rollback(snapshot);
        return TryPassThroughStatement(statement, target, out rewritten);
    }

    /// <summary>
    /// A statement that touches no WinForms API at all, emitted as written - the last resort, after
    /// every translation that knows a WinForms shape has had its chance.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Proof, not hope: the statement is bound against the base class library <em>without</em>
    /// WinForms (see <see cref="SemanticProjectContext"/>), so a single control, Form member or
    /// System.Drawing value anywhere in it fails the check. What passes is code that compiles to the
    /// same thing in the generated project - <c>_game.CloseCards();</c>, <c>string[] months = { ... };</c>,
    /// <c>if (CurrentPageIndex &lt; TotalPage)</c> - which the syntactic rules had to refuse only
    /// because they could not see what the names meant.
    /// </para>
    /// <para>
    /// The Form's own members it names must exist on the generated View: a carried field, or a
    /// helper that became real code and does not need awaiting. Non-implicit types are written
    /// namespace-qualified, so nothing can bind to an Avalonia type of the same name.
    /// </para>
    /// </remarks>
    private static bool TryPassThroughStatement(StatementSyntax statement, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (!TryPassThrough(statement, target, out var text, out var usesAwait))
        {
            return false;
        }

        foreach (var name in BoundMethodBody.DeclaredNames(statement))
        {
            target.Locals.Declare(name, LocalKind.Value);
        }

        rewritten = new RewrittenStatement(text, RequiresAsync: usesAwait);
        return true;
    }

    private static bool TryPassThrough(SyntaxNode node, IRewriteTarget target, out string text, out bool usesAwait)
    {
        text = "";
        usesAwait = false;

        // A node the rewriter built itself (a parsed condition, a synthesized expression) has no
        // meaning the model could report.
        if (target.Semantics is not { } semantics || node.SyntaxTree != semantics.Block.SyntaxTree)
        {
            return false;
        }

        if (!semantics.TryPassThrough(
                node,
                symbol => IsOwnMemberAvailable(symbol, target),
                out text,
                out usesAwait,
                local => target.Locals.TryGetBinding(local.Name, out var binding) && binding.Kind == LocalKind.Value
                    ? binding.VouchedType
                    : SpecialType.None))
        {
            return false;
        }

        target.Requirements.UsedPassThrough = true;
        return true;
    }

    /// <summary>A member of the Form that the generated View declares under the same name.</summary>
    private static bool IsOwnMemberAvailable(ISymbol symbol, IRewriteTarget target) => symbol switch
    {
        IFieldSymbol field => target.IsPromotedField(field.Name),
        // Awaiting it would need the call to be a statement of its own - see TryRewriteCallExpression.
        IMethodSymbol { MethodKind: MethodKind.Ordinary } method =>
            target.TryResolveHelperCall(method.Name, method.Parameters.Length, out var helper) && !helper.IsAsync,
        _ => false,
    };

    private static bool TryRewriteStatementCore(StatementSyntax statement, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        switch (statement)
        {
            case ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment }:
                return TryRewriteAssignment(assignment, target, out rewritten);

            case ExpressionStatementSyntax { Expression: InvocationExpressionSyntax invocation }:
                return TryRewriteInvocation(invocation, target, out rewritten);

            // `i++;` on its own line, not just as a `for` incrementor.
            case ExpressionStatementSyntax { Expression: PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax } increment
                when TryRewriteIncrement(increment.Expression, target, out var incrementText):
                rewritten = new RewrittenStatement($"{incrementText};");
                return true;

            case IfStatementSyntax ifStatement:
                // The print-dialog shape is matched whole: there is no printer to choose, so the
                // dialog moves into the destination picker the call it guarded now performs.
                return TryRewritePrintDialogIf(ifStatement, target, out rewritten)
                    || TryRewriteIf(ifStatement, target, out rewritten);

            case BlockSyntax block:
                return TryRewriteBlock(block, target, out rewritten);

            case UsingStatementSyntax usingStatement:
                return TryRewriteDrawingToolUsing(usingStatement, target, out rewritten);

            case ForEachStatementSyntax forEachStatement:
                return TryRewriteForEach(forEachStatement, target, out rewritten);

            case ForStatementSyntax forStatement:
                return TryRewriteFor(forStatement, target, out rewritten);

            case WhileStatementSyntax whileStatement:
                return TryRewriteWhile(whileStatement, target, out rewritten);

            case DoStatementSyntax doStatement:
                return TryRewriteDo(doStatement, target, out rewritten);

            case TryStatementSyntax tryStatement:
                return TryRewriteTry(tryStatement, target, out rewritten);

            case SwitchStatementSyntax switchStatement:
                return TryRewriteSwitch(switchStatement, target, out rewritten);

            // Jumps are only legal where the original put them - inside a loop or a switch - and
            // every compound statement is translated whole, so they land in the same place.
            case BreakStatementSyntax:
                rewritten = new RewrittenStatement("break;");
                return true;

            case ContinueStatementSyntax:
                rewritten = new RewrittenStatement("continue;");
                return true;

            // A rethrow inside a catch; `throw new X(...)` is not, because `new` is not something
            // this rewriter translates.
            case ThrowStatementSyntax { Expression: null }:
                rewritten = new RewrittenStatement("throw;");
                return true;

            case LocalDeclarationStatementSyntax declaration:
                return TryRewriteLocalDeclaration(declaration, target, out rewritten);

            // `return;` in a void handler - an early exit with nothing to translate.
            case ReturnStatementSyntax { Expression: null }:
                rewritten = new RewrittenStatement("return;");
                return true;

            // `return count + " items";` - never seen in a handler, which is void, but it is how
            // a value-returning code-behind helper ends.
            case ReturnStatementSyntax { Expression: { } returned }
                when TryRewriteExpression(returned, target, out var returnedText):
                rewritten = new RewrittenStatement($"return {returnedText};");
                return true;

            default:
                return false;
        }
    }
}
