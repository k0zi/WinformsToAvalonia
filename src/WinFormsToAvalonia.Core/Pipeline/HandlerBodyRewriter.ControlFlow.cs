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
/// Statement-level control flow - <c>if</c>, the loops, <c>try</c>, <c>switch</c>, blocks and local declarations - each translated only when every statement inside it is.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    private static bool TryRewriteIf(IfStatementSyntax ifStatement, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        if (TryRewriteFileDialogIf(ifStatement, target, out rewritten))
        {
            return true;
        }

        if (TryRewriteVisualDialogIf(ifStatement, target, out rewritten))
        {
            return true;
        }

        rewritten = default;

        if (!TryRewriteExpression(ifStatement.Condition, target, out var condition)
            || !TryRewriteBranch(ifStatement.Statement, target, out var thenBranch))
        {
            return false;
        }

        var parts = new List<RewrittenStatement> { thenBranch };
        var text = $"if ({condition})\n{{\n{Indent(thenBranch.Text)}\n}}";

        if (ifStatement.Else is { } elseClause)
        {
            if (!TryRewriteBranch(elseClause.Statement, target, out var elseBranch))
            {
                return false;
            }

            parts.Add(elseBranch);

            // `else if` reads better than a nested braced if, and the recursion already produced
            // exactly that text.
            text += elseClause.Statement is IfStatementSyntax
                ? $"\nelse {elseBranch.Text}"
                : $"\nelse\n{{\n{Indent(elseBranch.Text)}\n}}";
        }

        rewritten = Merge(text, parts);
        return true;
    }

    /// <summary>
    /// `foreach (var item in <collection>)`. The loop variable is a
    /// <see cref="LocalKind.Value"/> for the same reason any other local is: the collection
    /// expression had to translate, so it is a plain .NET value, and so are its elements.
    /// </summary>
    private static bool TryRewriteForEach(
        ForEachStatementSyntax forEach, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (DeclaredTypeText(forEach.Type) is not { } typeText
            || !TryRewriteExpression(forEach.Expression, target, out var collection))
        {
            return false;
        }

        var name = forEach.Identifier.ValueText;
        return TryRewriteLoopBody(
            $"foreach ({typeText} {name} in {collection})",
            forEach.Statement,
            target,
            [(name, LocalKind.Value)],
            out rewritten);
    }

    /// <summary>
    /// `for (var i = 0; i < n; i++)`. Only the single-declaration shape is taken - a comma-separated
    /// initializer list is rare enough in designer-era handler code not to be worth the ambiguity.
    /// </summary>
    private static bool TryRewriteFor(ForStatementSyntax forStatement, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (forStatement.Initializers.Count > 0)
        {
            return false;
        }

        // The loop variable is in scope for the condition and incrementors too, so it has to be
        // declared before either is translated - and popped again by TryRewriteLoopBody.
        var declared = new List<(string Name, LocalKind Kind)>();
        var header = "for (";

        if (forStatement.Declaration is { Variables: [{ Initializer.Value: { } initial } variable] } declaration)
        {
            if (DeclaredTypeText(declaration.Type) is not { } typeText
                || !TryRewriteExpression(initial, target, out var initialValue))
            {
                return false;
            }

            declared.Add((variable.Identifier.ValueText, LocalKind.Value));
            header += $"{typeText} {variable.Identifier.ValueText} = {initialValue}";
        }
        else if (forStatement.Declaration is not null)
        {
            return false;
        }

        // Declared up front so the condition and incrementors below can see the loop variable;
        // TryRewriteLoopBody pushes its own scope and re-declares them for the body.
        target.Locals.Push();
        try
        {
            foreach (var (name, kind) in declared)
            {
                target.Locals.Declare(name, kind);
            }

            var condition = "";
            if (forStatement.Condition is { } conditionExpression
                && !TryRewriteExpression(conditionExpression, target, out condition))
            {
                return false;
            }

            var incrementors = new List<string>();
            foreach (var incrementor in forStatement.Incrementors)
            {
                if (!TryRewriteIncrement(incrementor, target, out var text)
                    && !TryRewriteSideEffect(incrementor, target, out text))
                {
                    return false;
                }

                incrementors.Add(text);
            }

            header += $"; {condition}; {string.Join(", ", incrementors)})";
        }
        finally
        {
            target.Locals.Pop();
        }

        return TryRewriteLoopBody(header, forStatement.Statement, target, declared, out rewritten);
    }

    private static bool TryRewriteWhile(WhileStatementSyntax whileStatement, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        return TryRewriteExpression(whileStatement.Condition, target, out var condition)
            && TryRewriteLoopBody($"while ({condition})", whileStatement.Statement, target, [], out rewritten);
    }

    private static bool TryRewriteDo(DoStatementSyntax doStatement, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        // The body runs before the condition is first evaluated, and its locals are out of scope
        // there - the condition is translated against the enclosing scope, as C# resolves it.
        if (!TryRewriteLoopBody("do", doStatement.Statement, target, [], out var body)
            || !TryRewriteExpression(doStatement.Condition, target, out var condition))
        {
            return false;
        }

        rewritten = Merge($"{body.Text}\nwhile ({condition});", [body]);
        return true;
    }

    /// <summary>
    /// <c>try</c>/<c>catch</c>/<c>finally</c>, every block translated whole - the same rule as an
    /// <c>if</c> branch, for the same reason: a remainder can only be emitted after the statement.
    /// </summary>
    /// <remarks>
    /// A catch may name an exception type and a variable. The type has to be one this rewriter can
    /// place: a BCL exception from <see cref="KnownExceptions"/> (whose namespace the View then
    /// imports - the original file's usings do not come across, so an unqualified
    /// <c>IOException</c> would otherwise be a CS0246 in the generated project), or a name already
    /// qualified with <c>System.</c>. The variable is an ordinary value local, scoped to its catch
    /// block; a <c>when</c> filter translates like any condition.
    /// </remarks>
    private static bool TryRewriteTry(TryStatementSyntax tryStatement, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        var parts = new List<RewrittenStatement>();

        if (!TryRewriteBlock(tryStatement.Block, target, out var tryBlock))
        {
            return false;
        }

        parts.Add(tryBlock);
        var text = new System.Text.StringBuilder($"try\n{{\n{Indent(tryBlock.Text)}\n}}");

        foreach (var catchClause in tryStatement.Catches)
        {
            var header = "catch";
            target.Locals.Push();
            try
            {
                if (catchClause.Declaration is { } declaration)
                {
                    var written = declaration.Type.ToString().Replace("global::", "", StringComparison.Ordinal);
                    if (KnownExceptions.TryGetValue(written, out var exceptionNamespace))
                    {
                        target.Requirements.RequiredUsings.Add(exceptionNamespace);
                    }
                    else if (!(written.StartsWith("System.", StringComparison.Ordinal)
                        && written.EndsWith("Exception", StringComparison.Ordinal)))
                    {
                        return false;
                    }

                    var variable = declaration.Identifier.ValueText;
                    header += variable.Length > 0 ? $" ({declaration.Type} {variable})" : $" ({declaration.Type})";
                    if (variable.Length > 0)
                    {
                        target.Locals.Declare(variable, LocalKind.Value);
                    }
                }

                if (catchClause.Filter is { } filter)
                {
                    if (!TryRewriteExpression(filter.FilterExpression, target, out var filterText))
                    {
                        return false;
                    }

                    header += $" when ({filterText})";
                }

                if (!TryRewriteBlock(catchClause.Block, target, out var catchBlock))
                {
                    return false;
                }

                parts.Add(catchBlock);
                text.Append(CultureInfo.InvariantCulture, $"\n{header}\n{{\n{Indent(catchBlock.Text)}\n}}");
            }
            finally
            {
                target.Locals.Pop();
            }
        }

        if (tryStatement.Finally is { } finallyClause)
        {
            if (!TryRewriteBlock(finallyClause.Block, target, out var finallyBlock))
            {
                return false;
            }

            parts.Add(finallyBlock);
            text.Append(CultureInfo.InvariantCulture, $"\nfinally\n{{\n{Indent(finallyBlock.Text)}\n}}");
        }

        rewritten = Merge(text.ToString(), parts);
        return true;
    }

    /// <summary>The exceptions a catch may name unqualified, and the namespace each lives in.</summary>
    private static readonly Dictionary<string, string> KnownExceptions = new(StringComparer.Ordinal)
    {
        ["Exception"] = "System",
        ["ArgumentException"] = "System",
        ["ArgumentNullException"] = "System",
        ["ArgumentOutOfRangeException"] = "System",
        ["InvalidOperationException"] = "System",
        ["NotSupportedException"] = "System",
        ["NotImplementedException"] = "System",
        ["FormatException"] = "System",
        ["OverflowException"] = "System",
        ["DivideByZeroException"] = "System",
        ["NullReferenceException"] = "System",
        ["IndexOutOfRangeException"] = "System",
        ["InvalidCastException"] = "System",
        ["TimeoutException"] = "System",
        ["UnauthorizedAccessException"] = "System",
        ["OperationCanceledException"] = "System",
        ["ObjectDisposedException"] = "System",
        ["KeyNotFoundException"] = "System.Collections.Generic",
        ["IOException"] = "System.IO",
        ["FileNotFoundException"] = "System.IO",
        ["DirectoryNotFoundException"] = "System.IO",
        ["PathTooLongException"] = "System.IO",
        ["EndOfStreamException"] = "System.IO",
        ["TaskCanceledException"] = "System.Threading.Tasks",
    };

    /// <summary>
    /// A <c>switch</c> statement over a translatable value, with literal case labels - every
    /// section translated whole.
    /// </summary>
    /// <remarks>
    /// Labels are restricted to literals because a label is matched against the governing value's
    /// own type, and only a literal is certain to mean the same thing on both sides; a pattern, a
    /// <c>when</c> clause or an enum member from WinForms refuses. A section's statements share one
    /// scope, as they do in C#.
    /// </remarks>
    private static bool TryRewriteSwitch(SwitchStatementSyntax switchStatement, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        // Switching on a YesNoCancel answer: the DialogResult labels become the bool? it now is.
        var onAnswer = TryRewriteYesNoCancelOperand(switchStatement.Expression, target, out var governing);
        if (!onAnswer && !TryRewriteExpression(switchStatement.Expression, target, out governing))
        {
            return false;
        }

        var parts = new List<RewrittenStatement>();
        var text = new System.Text.StringBuilder($"switch ({governing})\n{{");

        target.Locals.Push();
        try
        {
            foreach (var section in switchStatement.Sections)
            {
                foreach (var label in section.Labels)
                {
                    switch (label)
                    {
                        case DefaultSwitchLabelSyntax:
                            text.Append("\n    default:");
                            break;
                        case CaseSwitchLabelSyntax { Value: LiteralExpressionSyntax literal } when !onAnswer:
                            text.Append(CultureInfo.InvariantCulture, $"\n    case {literal}:");
                            break;
                        case CaseSwitchLabelSyntax { Value: var answerLabel } when onAnswer
                            && TryReadYesNoCancelValue(answerLabel, out var answerValue):
                            text.Append(CultureInfo.InvariantCulture, $"\n    case {answerValue}:");
                            break;
                        default:
                            return false;
                    }
                }

                foreach (var statement in section.Statements)
                {
                    if (!TryRewriteStatement(statement, target, out var part))
                    {
                        return false;
                    }

                    parts.Add(part);
                    text.Append(CultureInfo.InvariantCulture, $"\n{Indent(Indent(part.Text))}");
                }
            }
        }
        finally
        {
            target.Locals.Pop();
        }

        text.Append("\n}");
        rewritten = Merge(text.ToString(), parts);
        return true;
    }

    /// <summary>
    /// The shared tail of every loop: declare the loop variables, translate the body
    /// all-or-nothing (as with an <c>if</c> branch), and brace it.
    /// </summary>
    private static bool TryRewriteLoopBody(
        string header,
        StatementSyntax body,
        IRewriteTarget target,
        IReadOnlyList<(string Name, LocalKind Kind)> loopVariables,
        out RewrittenStatement rewritten)
    {
        rewritten = default;

        target.Locals.Push();
        try
        {
            foreach (var (name, kind) in loopVariables)
            {
                target.Locals.Declare(name, kind);
            }

            if (!TryRewriteStatement(body, target, out var translatedBody))
            {
                return false;
            }

            rewritten = Merge($"{header}\n{{\n{Indent(translatedBody.Text)}\n}}", [translatedBody]);
            return true;
        }
        finally
        {
            target.Locals.Pop();
        }
    }

    /// <summary>An expression used for its side effect - an assignment, in a `for` incrementor.</summary>
    private static bool TryRewriteSideEffect(ExpressionSyntax expression, IRewriteTarget target, out string text)
    {
        text = "";

        if (expression is not AssignmentExpressionSyntax assignment
            || !TryRewriteAssignment(assignment, target, out var statement))
        {
            return false;
        }

        text = statement.Text.TrimEnd(';');
        return true;
    }

    /// <summary>
    /// `var` or a keyword type is kept; a named type could be a WinForms type whose translation
    /// is a different type entirely, so it is refused.
    /// </summary>
    private static string? DeclaredTypeText(TypeSyntax type) =>
        type.IsVar || PlainDotNetTypeCatalog.IsPlain(type) ? type.ToString() : null;

    /// <summary>
    /// One branch of an <c>if</c>, or the contents of a block - translated <b>whole or not at
    /// all</b>, unlike the top level.
    /// </summary>
    /// <remarks>
    /// The prefix rule cannot apply inside a compound statement: the un-migrated remainder is
    /// emitted as a comment *after* the whole statement, so a partially translated branch would
    /// silently drop its own tail with nothing at that spot to say so. All-or-nothing keeps the
    /// emitted code a faithful whole.
    /// </remarks>
    private static bool TryRewriteBranch(StatementSyntax branch, IRewriteTarget target, out RewrittenStatement rewritten) =>
        branch is IfStatementSyntax nestedIf
            ? TryRewriteIf(nestedIf, target, out rewritten)
            : TryRewriteStatement(branch, target, out rewritten);

    private static bool TryRewriteBlock(BlockSyntax block, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        var parts = new List<RewrittenStatement>();

        // Locals declared inside the block go out of scope with it, exactly as in C#.
        target.Locals.Push();
        try
        {
            foreach (var statement in block.Statements)
            {
                if (!TryRewriteStatement(statement, target, out var part))
                {
                    return false;
                }

                parts.Add(part);
            }
        }
        finally
        {
            target.Locals.Pop();
        }

        rewritten = Merge(string.Join("\n", parts.Select(p => p.Text)), parts);
        return true;
    }

    /// <summary>
    /// `var x = <expr>;` - the local becomes usable by every later statement in its scope.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two initializer shapes are accepted. A translatable *expression* yields a
    /// <see cref="LocalKind.Value"/>: since such an expression can only be built from literals,
    /// catalog properties and safe BCL statics, its result is always a plain .NET value, so
    /// members of it are plain .NET too. `new SomeForm()` yields a
    /// <see cref="LocalKind.FormView"/>, which only the navigation calls accept - that shape is
    /// handled here rather than in the general expression grammar so `new` cannot leak into
    /// arbitrary expressions.
    /// </para>
    /// <para>
    /// `using var dialog = new SomeForm();` drops the `using`: an Avalonia Window is not
    /// IDisposable, so there is no disposal to preserve. On any other initializer a `using` is
    /// refused rather than silently dropped, since that would discard a real Dispose call.
    /// </para>
    /// </remarks>
    private static bool TryRewriteLocalDeclaration(
        LocalDeclarationStatementSyntax declaration, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (declaration.Declaration.Variables is not [{ Initializer.Value: { } initializer } variable]
            || declaration.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword)))
        {
            return false;
        }

        var name = variable.Identifier.ValueText;
        var isUsing = !declaration.UsingKeyword.IsKind(SyntaxKind.None);

        // `var answer = MessageBox.Show(..., MessageBoxButtons.YesNoCancel);` - the usual way a
        // three-way question is asked, because its answer is then compared more than once.
        if (!isUsing
            && (declaration.Declaration.Type.IsVar || declaration.Declaration.Type.ToString() is "DialogResult")
            && TryRewriteYesNoCancelCall(initializer, target, out var question))
        {
            target.Locals.Declare(name, LocalKind.YesNoCancelAnswer);
            rewritten = new RewrittenStatement($"var {name} = {question};");
            return true;
        }

        // `new SomeForm()` - the only construction this rewriter understands.
        if (initializer is ObjectCreationExpressionSyntax { ArgumentList: null or { Arguments.Count: 0 } } creation
            && target.TryResolveFormView(RoslynTypeNameHelper.GetSimpleTypeName(creation.Type), out var view))
        {
            target.Locals.Declare(
                name, LocalKind.FormView, winFormsTypeName: RoslynTypeNameHelper.GetSimpleTypeName(creation.Type));
            rewritten = new RewrittenStatement(
                $"var {name} = new {view.ViewClassName}();",
                RequiredUsings: [view.ViewNamespace]);
            return true;
        }

        // `var button = (Button)sender!;` - in a handler wired to exactly one control, `sender`
        // provably *is* that control, so the local becomes another name for its field and the
        // cast disappears. Casting it to the Avalonia element type instead would need the type
        // this converter deliberately does not have a semantic model for.
        // `var root = this.treeView1.Nodes.Add("Reloaded");` - WinForms hands back the node it
        // just made. Avalonia has no such call, so the one statement becomes the two it stood for:
        // make the item, then add it. The local is the same node either way.
        if (!isUsing
            && initializer is InvocationExpressionSyntax nodeAdd
            && TrySplitInvocation(nodeAdd, out var nodeReceiver, out var nodeMethod)
            && nodeMethod == "Add"
            && nodeReceiver is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Nodes" } nodesAccess
            && TryResolveTreeReceiver(nodesAccess.Expression, target, out var nodeOwner)
            && nodeAdd.ArgumentList.Arguments is [{ Expression: { } nodeHeader }]
            && TryRewriteExpression(nodeHeader, target, out var nodeHeaderText))
        {
            target.Locals.Declare(name, LocalKind.TreeNode);
            rewritten = new RewrittenStatement(
                $"var {name} = new TreeViewItem {{ Header = {nodeHeaderText} }};\n"
                + $"{nodeOwner}.Items.Add({name});");
            return true;
        }

        // `var column = tableLayoutPanel1.GetColumn(label);`, `var label = (Label)tableLayoutPanel1.Controls[i];`,
        // `var label = tableLayoutPanel1.GetControlFromPosition(c, r);` - see HandlerBodyRewriter.TableLayout.cs.
        if (!isUsing && TryRewriteTableLayoutDeclaration(declaration.Declaration.Type, name, initializer, target, out rewritten))
        {
            return true;
        }

        // `var button = sender as Button;` says the same as the cast wherever the cast is admissible:
        // every control the handler is wired to *is* a Button, so `as` never yields null.
        if (!isUsing
            && StripSuppression(initializer) switch
            {
                CastExpressionSyntax c => (c.Type, (ExpressionSyntax?)c.Expression),
                BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AsExpression, Right: TypeSyntax asType } a => (asType, a.Left),
                _ => ((TypeSyntax?)null, (ExpressionSyntax?)null),
            } is ({ } senderCastType, { } senderOperand)
            && StripSuppression(senderOperand) is IdentifierNameSyntax { Identifier.ValueText: "sender" }
            && target.TryResolveSenderCast(senderCastType, name, out var senderField, out var senderStatement))
        {
            target.Locals.Declare(name, LocalKind.Control, senderField);
            rewritten = new RewrittenStatement(senderStatement);
            return true;
        }

        // `var button = new Button { Text = "Go" };` / `ToolStripItem[] items = { label };` -
        // a control the body creates itself. See HandlerBodyRewriter.RuntimeControls.cs.
        // `var p = new Pen(Color.Black, 2);` - also `using var`, which Avalonia's Pen cannot take.
        if (TryRewriteDrawingToolDeclaration(declaration.Declaration.Type, name, initializer, target, out rewritten))
        {
            return true;
        }

        if (!isUsing && TryRewriteRuntimeControlDeclaration(declaration.Declaration.Type, name, initializer, target, out rewritten))
        {
            return true;
        }

        if (isUsing || !TryRewriteExpression(initializer, target, out var value))
        {
            return false;
        }

        // The declared type is kept only when it is a keyword type; a named one could be a
        // WinForms type whose translation is a different type entirely.
        if (DeclaredTypeText(declaration.Declaration.Type) is not { } typeText)
        {
            return false;
        }

        target.Locals.Declare(name, LocalKind.Value);
        rewritten = new RewrittenStatement($"{typeText} {name} = {value};");
        return true;
    }

    /// <summary>Combines the children's text with the union of everything they need.</summary>
    private static RewrittenStatement Merge(string text, IReadOnlyList<RewrittenStatement> parts) =>
        new(
            text,
            [.. parts.SelectMany(p => p.RequiredUsings).Distinct(StringComparer.Ordinal)],
            [.. parts.SelectMany(p => p.RequiredFallbackKeys).Distinct(StringComparer.Ordinal)],
            parts.Any(p => p.RequiresAsync));

    private static string Indent(string text) =>
        string.Join("\n", text.Split('\n').Select(l => l.Length == 0 ? l : "    " + l));
}
