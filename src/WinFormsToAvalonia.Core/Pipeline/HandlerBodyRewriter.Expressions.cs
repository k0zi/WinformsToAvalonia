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
/// Expressions: invocations, member access, interpolated strings, navigation to another Form, and the shared argument helpers.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    /// <summary>`i++` / `--i` on a local - the shape a `for` incrementor almost always is.</summary>
    private static bool TryRewriteIncrement(ExpressionSyntax expression, IRewriteTarget target, out string text)
    {
        text = "";

        var (operand, format) = expression switch
        {
            PostfixUnaryExpressionSyntax postfix => (postfix.Operand, $"{{0}}{postfix.OperatorToken}"),
            PrefixUnaryExpressionSyntax prefix when prefix.OperatorToken.IsKind(SyntaxKind.PlusPlusToken)
                || prefix.OperatorToken.IsKind(SyntaxKind.MinusMinusToken) => (prefix.Operand, $"{prefix.OperatorToken}{{0}}"),
            _ => (null, ""),
        };

        if (operand is IdentifierNameSyntax { Identifier.ValueText: var name }
            && target.Locals.TryGet(name, out var kind))
        {
            if (kind != LocalKind.Value)
            {
                return false;
            }

            text = string.Format(CultureInfo.InvariantCulture, format, name);
            return true;
        }

        // `pageNumber++` / `this.pageNumber++` on a Form field this run carries over - the same
        // rule as an assignment to one (see TryRewriteAssignment). After the locals, which shadow.
        if (operand is not null && FormFieldNameOf(operand) is { } field && target.IsPromotedField(field))
        {
            text = string.Format(CultureInfo.InvariantCulture, format, field);
            return true;
        }

        return false;
    }

    /// <summary>
    /// One shape of call statement: <c>null</c> when the call is not that shape, so the next matcher
    /// is asked; <c>true</c> when it translated; <c>false</c> when it <em>is</em> that shape and
    /// cannot be translated - which ends the search, because a later, more general matcher would
    /// only get the same call wrong.
    /// </summary>
    private delegate bool? InvocationMatcher(
        ExpressionSyntax? receiver,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out RewrittenStatement rewritten);

    /// <summary>A matcher whose refusal only means "not mine": the search goes on.</summary>
    private delegate bool FallThroughMatcher(
        ExpressionSyntax? receiver,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out RewrittenStatement rewritten);

    private static InvocationMatcher OrNext(FallThroughMatcher matcher) =>
        (ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten) =>
            matcher(receiver, methodName, invocation, target, out rewritten) ? true : null;

    /// <summary>
    /// Every call-statement shape, in the order they are tried. The order is the meaning: a specific
    /// shape (a Timer's <c>Start()</c>) has to be asked before a general one (a catalog control
    /// method), and everything after <see cref="WindowApisOnly"/> exists only on a View.
    /// </summary>
    private static readonly InvocationMatcher[] InvocationMatchers =
    [
        // `Properties.Settings.Default.Save();` (and Reload/Reset), on the generated class.
        ProjectSettingsCall,
        // `this.Invoke(...)` / `BeginInvoke(...)` - back onto the UI thread.
        OrNext(TryRewriteUiThreadMarshal),
        // `new SettingsForm().ShowDialog();` / `.Show();` - opening another converted Form.
        NewFormNavigation,
        // The same call on a local the pass already resolved to a View - the
        // `var dialog = new SettingsForm(); dialog.ShowDialog(this);` shape.
        LocalViewNavigation,
        // `panel1.Controls.Add(button);` / `statusStrip1.Items.Add(label);` - a control the body
        // created, given a parent. See HandlerBodyRewriter.RuntimeControls.cs.
        OrNext(TryRewriteChildCollectionCall),
        // `itemsTreeView.Nodes.Add("Documents");` / `.Nodes.Clear();` - building a tree at run
        // time, which is most of what a Form_Load does to one.
        OrNext(TryRewriteTreeNodeCall),
        // `treeView1.ExpandAll();` - one WinForms call, one Avalonia loop.
        OrNext(TryRewriteExpandAll),
        // `printDocument1.Print();` / a print dialog's ShowDialog - see TryRewritePrintCall.
        OrNext(TryRewritePrintCall),
        // `checkedListBox1.SetItemChecked(0, true);` - the per-item tick.
        OrNext(CheckedListItemCall),
        // `e.Graphics.DrawString(...)` - its own shape, see TryRewriteDrawString.
        OrNext(TryRewriteDrawString),
        // `e.Graphics.DrawEllipse(...)` inside a Paint handler.
        OrNext(TryRewriteGraphicsCall),
        // `listView1.Items.Add(new ListViewItem("x"));` - into the ListBox a ListView became, or
        // as a row of the Details-mode DataGrid's collection. See TryRewriteListViewItemCall.
        OrNext(TryRewriteListViewItemCall),
        // `comboBox1.Items.Clear();` / `.Add(x)` / `.AddRange(array)` - a list filled from code.
        OrNext(TryRewriteListItemsCall),
        // `clockTimer.Start();` - a DispatcherTimer keeps the same two verbs.
        OrNext(DispatcherTimerCall),
        // `control.Clear();` / `control.AppendText(x);` - see ControlMethodCall.
        OrNext(ControlMethodCall),
        // `SetBusy(false);` / `this.SetBusy(false);` - see PromotedHelperCall.
        OrNext(PromotedHelperCall),
        // `errorProvider1.SetError(this.nameTextBox, "…")` - see TryRewriteSetError.
        OrNext(SetErrorCall),
        // `Thread.Sleep(100);` / `File.WriteAllText(path, text);` - see SafeStaticCall.
        OrNext(SafeStaticCall),
        // `soundPlayer1.Play();` / `eventLog1.WriteEntry("...");` - see ComponentCall.
        OrNext(ComponentCall),
        WindowApisOnly,
        // Form lifetime members, called bare or through `this`. The View *is* the Window.
        FormLifetimeCall,
        OrNext(MessageBoxCall),
        // `Clipboard.SetText(x)` - see ClipboardCall.
        OrNext(ClipboardCall),
        OrNext(ApplicationExitCall),
    ];

    private static bool TryRewriteInvocation(
        InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (!TrySplitInvocation(invocation, out var receiver, out var methodName))
        {
            return false;
        }

        foreach (var matcher in InvocationMatchers)
        {
            if (matcher(receiver, methodName, invocation, target, out rewritten) is { } decided)
            {
                return decided;
            }
        }

        rewritten = default;
        return false;
    }

    private static bool? ProjectSettingsCall(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        if (receiver is null || !ExpressionEvaluator.IsProjectSettingsInstance(receiver))
        {
            return null;
        }

        if (target.ProjectSettings.IsEmpty
            || !ProjectSettingsAccess.Methods.Contains(methodName)
            || invocation.ArgumentList.Arguments.Count != 0)
        {
            return false;
        }

        rewritten = new RewrittenStatement($"{target.ProjectSettings.InstanceExpression}.{methodName}();");
        return true;
    }

    private static bool? NewFormNavigation(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        return receiver is ObjectCreationExpressionSyntax creation
            ? TryRewriteFormNavigation(creation, methodName, invocation, target, out rewritten)
            : null;
    }

    private static bool? LocalViewNavigation(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        return receiver is IdentifierNameSyntax { Identifier.ValueText: var dialogLocal }
            && target.Locals.TryGet(dialogLocal, out var dialogKind)
            && dialogKind == LocalKind.FormView
                ? TryRewriteViewNavigationCall(dialogLocal, methodName, invocation, target, out rewritten)
                : null;
    }

    private static bool CheckedListItemCall(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        if (!TryRewriteCheckedListItem(receiver, methodName, invocation, target, out var checkedItem))
        {
            return false;
        }

        rewritten = new RewrittenStatement($"{checkedItem};");
        return true;
    }

    private static bool DispatcherTimerCall(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        if (invocation.ArgumentList.Arguments.Count != 0
            || receiver is null
            || !target.TryResolveControlField(receiver, out var timerField)
            || !target.IsDispatcherTimerField(timerField)
            || !DispatcherTimerMemberCatalog.TryGetMethod(methodName, out var timerMethod))
        {
            return false;
        }

        rewritten = new RewrittenStatement($"{timerField}.{timerMethod}();");
        return true;
    }

    /// <summary>
    /// A method with an exact Avalonia equivalent, per ControlMethodCatalog. The arguments go
    /// through the ordinary expression path first, so one reaching for a WinForms API refuses the
    /// whole call.
    /// </summary>
    private static bool ControlMethodCall(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        if (receiver is null
            || !(target.TryResolveControlField(receiver, out var controlField)
                || target.TryResolveVendorControlField(receiver, out controlField))
            || !TryRewriteArguments(invocation, target, out var methodArguments)
            || !target.TryResolveControlMethod(controlField, methodName, methodArguments, out var call))
        {
            return false;
        }

        rewritten = new RewrittenStatement(call);
        return true;
    }

    /// <summary>
    /// A code-behind helper this run emitted as real code. An async one is only callable here, as
    /// a statement: awaiting it inside a larger expression would need parenthesizing rules this
    /// rewriter does not model.
    /// </summary>
    private static bool PromotedHelperCall(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        if (receiver is not (null or ThisExpressionSyntax)
            || !target.TryResolveHelperCall(methodName, invocation.ArgumentList.Arguments.Count, out var helper)
            || !TryRewriteArguments(invocation, target, out var helperArguments))
        {
            return false;
        }

        var await_ = helper.IsAsync ? "await " : "";
        rewritten = new RewrittenStatement(
            $"{await_}{methodName}({string.Join(", ", helperArguments)});",
            RequiresAsync: helper.IsAsync);
        return true;
    }

    private static bool SetErrorCall(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten) =>
        TryRewriteSetError(invocation, receiver, methodName, target, out rewritten);

    /// <summary>
    /// A call on a safe BCL type used for its side effect. The expression path already accepts
    /// these; a statement is the other half, and the shape a save-dialog handler reaches for on its
    /// very next line.
    /// </summary>
    private static bool SafeStaticCall(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        if (receiver is null
            || !IsSafeStaticReceiver(receiver, out _)
            || !TryRewriteCallExpression(invocation, target, out var staticCall))
        {
            return false;
        }

        rewritten = new RewrittenStatement($"{staticCall};");
        return true;
    }

    /// <summary>
    /// A call on an unchanged .NET component. The arguments still go through the ordinary
    /// expression path, so one that names a control is translated and one that names a WinForms
    /// API refuses.
    /// </summary>
    private static bool ComponentCall(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        if (receiver is null
            || !TryRewriteComponentPath(receiver, target, out _)
            || !TryRewriteCallExpression(invocation, target, out var componentCall))
        {
            return false;
        }

        rewritten = new RewrittenStatement($"{componentCall};");
        return true;
    }

    /// <summary>The fence before the matchers that only a View can answer: a ViewModel stops here.</summary>
    private static bool? WindowApisOnly(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        return target.AllowsWindowApis ? null : false;
    }

    private static bool? FormLifetimeCall(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        if (receiver is not (null or ThisExpressionSyntax))
        {
            return null;
        }

        if (invocation.ArgumentList.Arguments.Count > 0)
        {
            return false;
        }

        switch (methodName)
        {
            // The Form's drawing lives on its paint layer, and repainting has to follow it.
            case "Invalidate" or "Refresh" when target.TryResolveFormPaintLayer(out var paintLayer):
                rewritten = new RewrittenStatement($"{paintLayer}.InvalidateVisual();");
                return true;

            // Only a Window has these. A converted UserControl is not one and cannot reach
            // one - Avalonia's UserControl has no Close/Show/Activate at all - so emitting
            // them there would not compile.
            case "Close" when target.ReachesWindow:
                rewritten = new RewrittenStatement($"{target.WindowMemberPrefix}Close();");
                return true;
            case "Activate" when target.ReachesWindow:
                rewritten = new RewrittenStatement($"{target.WindowMemberPrefix}Activate();");
                return true;
            case "Show" when target.ReachesWindow:
                rewritten = new RewrittenStatement($"{target.WindowMemberPrefix}Show();");
                return true;

            // On a UserControl the same call means what it meant in WinForms: make me
            // visible. Which is also why Hide() needs no host check at all.
            case "Show":
                rewritten = new RewrittenStatement("IsVisible = true;");
                return true;
            case "Hide":
                // Avalonia's Window.Hide() exists, but WinForms' Hide() on a control means
                // Visible = false; using IsVisible keeps one meaning for both.
                rewritten = new RewrittenStatement("IsVisible = false;");
                return true;
        }

        return false;
    }

    private static bool MessageBoxCall(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        return receiver is not null
            && MessageBoxReceivers.IsMessageBox(receiver)
            && methodName == "Show"
            && TryRewriteMessageBox(invocation, target, out rewritten);
    }

    /// <summary>
    /// Avalonia's clipboard hangs off the TopLevel and is async, so this makes the handler async -
    /// the same consequence a message box has.
    /// </summary>
    private static bool ClipboardCall(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        if (receiver is not IdentifierNameSyntax { Identifier.ValueText: "Clipboard" }
            || methodName != "SetText"
            || invocation.ArgumentList.Arguments is not [{ Expression: var clipboardText }]
            || !TryRewriteExpression(clipboardText, target, out var clipboardValue))
        {
            return false;
        }

        rewritten = new RewrittenStatement(
            // SetTextAsync is an extension method on IClipboard, so the namespace matters -
            // and TopLevel.Clipboard is nullable, so the argument needs the second `!` to
            // keep the generated project warning-free under nullable.
            $"await TopLevel.GetTopLevel(this)!.Clipboard!.SetTextAsync({clipboardValue});",
            RequiredUsings: ["Avalonia.Controls", "Avalonia.Input.Platform"],
            RequiresAsync: true);
        return true;
    }

    private static bool ApplicationExitCall(
        ExpressionSyntax? receiver, string methodName, InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;
        if (receiver is not IdentifierNameSyntax { Identifier.ValueText: "Application" }
            || methodName != "Exit"
            || invocation.ArgumentList.Arguments.Count != 0)
        {
            return false;
        }

        rewritten = new RewrittenStatement(
            "(Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();",
            RequiredUsings: ["Avalonia", "Avalonia.Controls.ApplicationLifetimes"]);
        return true;
    }

    /// <summary>
    /// Opening another converted Form. The generated View sets its own DataContext in its
    /// constructor, so the translated call needs nothing the original did not have.
    /// </summary>
    /// <remarks>
    /// Only the bare statement forms are taken. `if (new F().ShowDialog() == DialogResult.OK)`
    /// - the shape most WinForms code actually uses - is left alone on purpose: Avalonia's
    /// ShowDialog returns a Task whose result is whatever the dialog passed to Close(), so
    /// translating the call without the branch around it would silently change the control flow.
    /// </remarks>
    private static bool TryRewriteFormNavigation(
        ObjectCreationExpressionSyntax creation,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out RewrittenStatement rewritten)
    {
        rewritten = default;

        // The generated View constructor takes no arguments, so a Form built with any would not
        // survive the translation intact.
        if (creation.ArgumentList is { Arguments.Count: > 0 }
            || !target.TryResolveFormView(RoslynTypeNameHelper.GetSimpleTypeName(creation.Type), out var view))
        {
            return false;
        }

        return TryRewriteViewNavigationCall(
            $"new {view.ViewClassName}()", methodName, invocation, target, out rewritten, view.ViewNamespace);
    }

    /// <summary>
    /// Emits the navigation call itself, given whatever already evaluates to the target View -
    /// a fresh `new SomeView()` or a local that holds one.
    /// </summary>
    private static bool TryRewriteViewNavigationCall(
        string viewExpression,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out RewrittenStatement rewritten,
        string? requiredUsing = null)
    {
        rewritten = default;
        IReadOnlyList<string> usings = requiredUsing is null ? [] : [requiredUsing];

        // ShowDialog's only argument is the owner, which the translated call supplies itself.
        if (invocation.ArgumentList.Arguments.Count > 1)
        {
            return false;
        }

        switch (methodName)
        {
            case "ShowDialog" when target.ReachesWindow:
                rewritten = new RewrittenStatement(
                    $"await {viewExpression}.ShowDialog({target.WindowExpression});",
                    RequiredUsings: usings,
                    RequiresAsync: true);
                return true;

            case "Show" when invocation.ArgumentList.Arguments.Count == 0:
                rewritten = new RewrittenStatement($"{viewExpression}.Show();", RequiredUsings: usings);
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Rebuilds an expression with every control-property access replaced by its target-side
    /// equivalent, refusing anything whose meaning cannot be established syntactically.
    /// </summary>
    private static bool TryRewriteExpression(ExpressionSyntax expression, IRewriteTarget target, out string text)
    {
        var snapshot = target.Checkpoint();
        if (TryRewriteExpressionCore(expression, target, out text))
        {
            return true;
        }

        target.Rollback(snapshot);

        // An expression has no channel for "this needs awaiting" other than the requirements, and
        // an await inside a larger expression is exactly what this rewriter avoids reasoning about.
        if (TryPassThrough(expression, target, out text, out var usesAwait) && !usesAwait)
        {
            return true;
        }

        text = "";
        return false;
    }

    /// <summary>
    /// <c>sender is Label label</c> / <c>sender is not Label label</c> / <c>sender is Label</c> - the
    /// shared handler's way of naming the control that raised it. See
    /// <see cref="IRewriteTarget.TryResolveSenderType"/> for when it is admissible.
    /// </summary>
    private static bool TryRewriteSenderTypeTest(ExpressionSyntax expression, IRewriteTarget target, out string text)
    {
        text = "";

        static bool IsSender(ExpressionSyntax operand) =>
            StripSuppression(operand) is IdentifierNameSyntax { Identifier.ValueText: "sender" };

        switch (expression)
        {
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.IsExpression, Right: TypeSyntax isType } isExpression
                when IsSender(isExpression.Left):
                if (!target.TryResolveSenderType(isType, null, out var isElement))
                {
                    return false;
                }

                text = $"sender is {isElement}";
                return true;

            case IsPatternExpressionSyntax pattern when IsSender(pattern.Expression):
                var negated = false;
                var inner = pattern.Pattern;
                if (inner is UnaryPatternSyntax { OperatorToken.RawKind: (int)SyntaxKind.NotKeyword } not)
                {
                    negated = true;
                    inner = not.Pattern;
                }

                var (type, local) = inner switch
                {
                    DeclarationPatternSyntax { Designation: SingleVariableDesignationSyntax designation } declaration =>
                        (declaration.Type, designation.Identifier.ValueText),
                    TypePatternSyntax typePattern => (typePattern.Type, (string?)null),
                    _ => ((TypeSyntax?)null, (string?)null),
                };

                if (type is null || !target.TryResolveSenderType(type, local, out var element))
                {
                    return false;
                }

                text = $"sender is {(negated ? "not " : "")}{element}{(local is null ? "" : " " + local)}";
                return true;

            default:
                return false;
        }
    }

    private static bool TryRewriteExpressionCore(ExpressionSyntax expression, IRewriteTarget target, out string text)
    {
        text = "";

        if (TryRewriteInvokeRequired(expression, target, out text))
        {
            return true;
        }

        if (TryRewriteSenderTypeTest(expression, target, out text))
        {
            return true;
        }

        if (TryRewriteTableLayoutExpression(expression, target, out text))
        {
            return true;
        }

        switch (expression)
        {
            case LiteralExpressionSyntax:
                text = expression.ToString();
                return true;

            // `e.Data!` - see StripSuppression: the assertion is about the WinForms expression.
            case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } suppressed:
                return TryRewriteExpression(suppressed.Operand, target, out text);

            case ParenthesizedExpressionSyntax parenthesized:
                if (!TryRewriteExpression(parenthesized.Expression, target, out var inner))
                {
                    return false;
                }

                text = $"({inner})";
                return true;

            case PrefixUnaryExpressionSyntax prefix:
                if (!TryRewriteExpression(prefix.Operand, target, out var operand))
                {
                    return false;
                }

                text = $"{prefix.OperatorToken}{operand}";
                return true;

            // `dlg.ShowDialog(this) == DialogResult.OK` - checked before the generic binary case,
            // because neither operand translates on its own.
            case BinaryExpressionSyntax comparison
                when TryRewriteDialogResultComparison(comparison, target, out text):
                return true;

            // `MessageBox.Show(..., MessageBoxButtons.YesNo) == DialogResult.No` - the same shape,
            // against the bundled dialog rather than a converted Form.
            case BinaryExpressionSyntax comparison
                when TryRewriteMessageBoxComparison(comparison, target, out text):
                return true;

            // A YesNoCancel answer compared with a DialogResult member - asked inline or kept in a local.
            case BinaryExpressionSyntax answerComparison
                when TryRewriteYesNoCancelComparison(answerComparison, target, out text):
                return true;

            // `Clipboard.GetText()` - async in Avalonia, and awaited right where it was called, which
            // C# allows anywhere in an async method's expression and keeps the evaluation order.
            // WinForms returns "" when the clipboard holds no text; Avalonia returns null, hence `??`.
            // Not in a Closing handler, where nothing may await (see AllowsAsync).
            case InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax
                {
                    Expression: IdentifierNameSyntax { Identifier.ValueText: "Clipboard" },
                    Name.Identifier.ValueText: "GetText",
                },
                ArgumentList.Arguments.Count: 0,
            } when target.AllowsAsync:
                target.Requirements.RequiresAsync = true;
                target.Requirements.RequiredUsings.Add("Avalonia.Controls");
                target.Requirements.RequiredUsings.Add("Avalonia.Input.Platform");
                text = "(await TopLevel.GetTopLevel(this)!.Clipboard!.TryGetTextAsync() ?? string.Empty)";
                return true;

            // KeyPress's `char.IsDigit(e.KeyChar)` and `e.KeyChar == 'x'`, over TextInput's string.
            case InvocationExpressionSyntax charTest
                when TryRewriteKeyCharTest(charTest, target, out text):
                return true;

            case BinaryExpressionSyntax charComparison
                when TryRewriteKeyCharComparison(charComparison, target, out text):
                return true;

            // `e.KeyCode == Keys.Enter` - two enums that name members differently, so only the
            // comparison as a whole has an answer.
            case BinaryExpressionSyntax keyComparison
                when TryRewriteKeyComparison(keyComparison, target, out text):
                return true;

            case BinaryExpressionSyntax binary:
                if (!TryRewriteExpression(binary.Left, target, out var binaryLeft)
                    || !TryRewriteExpression(binary.Right, target, out var binaryRight))
                {
                    return false;
                }

                text = $"{binaryLeft} {binary.OperatorToken} {binaryRight}";
                return true;

            case ConditionalExpressionSyntax conditional:
                if (!TryRewriteExpression(conditional.Condition, target, out var condition)
                    || !TryRewriteExpression(conditional.WhenTrue, target, out var whenTrue)
                    || !TryRewriteExpression(conditional.WhenFalse, target, out var whenFalse))
                {
                    return false;
                }

                text = $"{condition} ? {whenTrue} : {whenFalse}";
                return true;

            // A local this pass declared earlier. Only Value locals are usable as expressions -
            // a FormView is not a value, it is something you open.
            case IdentifierNameSyntax identifier
                when target.Locals.TryGet(identifier.Identifier.ValueText, out var kind) && kind == LocalKind.Value:
                text = identifier.Identifier.ValueText;
                return true;

            // `isBusy` - a private field of the original Form that this run carries over. After
            // the local case above, so a local of that name shadows it, exactly as in C#.
            case IdentifierNameSyntax { Identifier.ValueText: var fieldName } when target.IsPromotedField(fieldName):
                text = fieldName;
                return true;

            // The bare `Text` a Form's own code uses for its title. After the local case above,
            // so a local of that name shadows it.
            case IdentifierNameSyntax when TryRewriteWindowPropertyRead(expression, target, out text):
                return true;

            case ConditionalAccessExpressionSyntax conditional:
                return TryRewriteConditionalAccess(conditional, target, out text);

            case InterpolatedStringExpressionSyntax interpolated:
                return TryRewriteInterpolatedString(interpolated, target, out text);

            // `Properties.Resources.Greeting` - a string entry of the project's resource file, which
            // the generated project carries as a class of the same shape.
            case MemberAccessExpressionSyntax resource
                when ExpressionEvaluator.TryGetProjectResourceName(resource) is { } resourceName
                    && target.ProjectStrings.Names.Contains(resourceName):
                text = $"{target.ProjectStrings.ClassExpression}.{resourceName}";
                return true;

            // `Properties.Settings.Default.UserName` - the generated class has the same member.
            case MemberAccessExpressionSyntax setting
                when ExpressionEvaluator.TryGetProjectSettingName(setting) is { } settingName
                    && target.ProjectSettings.Readable.Contains(settingName):
                text = $"{target.ProjectSettings.InstanceExpression}.{settingName}";
                return true;

            case MemberAccessExpressionSyntax memberAccess:
                return TryRewriteMemberAccess(memberAccess, target, out text);

            case InvocationExpressionSyntax invocation:
                return TryRewriteCallExpression(invocation, target, out text);

            // `(string[])e.Data.GetData(DataFormats.FileDrop)` - the one cast this rewriter
            // understands, because the thing being cast is a payload it knows the shape of.
            case CastExpressionSyntax payloadCast
                when TryRewriteDragPayloadRead(payloadCast, target, out text):
                return true;

            // `(string)comboBox1.Items[i]` - a cast to a type that is the same type on both sides,
            // of a value that translates. Parenthesized where the operand came out as more than a
            // single term, so the cast cannot bind tighter than it did in the original.
            case CastExpressionSyntax { Type: var castType } plainCast
                when PlainDotNetTypeCatalog.IsPlain(castType)
                    && TryRewriteExpression(plainCast.Expression, target, out var castOperand):
                text = IsSingleTerm(plainCast.Expression)
                    ? $"({castType}){castOperand}"
                    : $"({castType})({castOperand})";
                return true;

            // `comboBox1.Items[i]` - see TryRewriteListItemRead.
            case ElementAccessExpressionSyntax itemAccess
                when TryRewriteListItemRead(itemAccess, target, out text):
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// <c>x?.Trim()</c> / <c>x?.Text.Length</c> - a null-conditional access on something that
    /// already translates to a value.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The receiver has to translate as an <em>expression</em>, which is exactly the condition
    /// that makes the rest safe: everything this rewriter can produce as a value is a plain BCL
    /// value, so the members hanging off it are ordinary .NET and survive verbatim. A control
    /// field does not translate as an expression, so <c>textBox1?.Text</c> falls through to the
    /// ordinary refusal rather than being quietly reinterpreted.
    /// </para>
    /// <para>
    /// Only member accesses and zero-argument calls in the chain. An argument could name a
    /// control (<c>s?.StartsWith(this.prefixBox.Text)</c>), and emitting the chain verbatim would
    /// leave it untranslated - so the whole thing is refused rather than half-rewritten. Lifting
    /// that means rebuilding the chain rather than copying it, which is more machinery than the
    /// shape has earned.
    /// </para>
    /// </remarks>
    private static bool TryRewriteConditionalAccess(
        ConditionalAccessExpressionSyntax conditional, IRewriteTarget target, out string text)
    {
        text = "";

        // `tabControl1.SelectedTab?.Text` - the selected tab is a whole shape rather than a
        // property, so it is matched before the general chain rule.
        if (TryRewriteSelectedTabHeader(conditional, target, out text))
        {
            return true;
        }

        if (!TryRewriteExpression(conditional.Expression, target, out var receiver)
            || !IsVerbatimBindingChain(conditional.WhenNotNull))
        {
            return false;
        }

        // The `?` lives on the operator token, not on WhenNotNull, so it has to be put back
        // explicitly. Keeping it matters: the receiver is often provably non-null here (a
        // null-guarded string read), but a plain local is not, and dropping the operator there
        // would turn a safe call into a NullReferenceException.
        text = $"{receiver}{conditional.OperatorToken}{conditional.WhenNotNull}";
        return true;
    }

    private static bool Refuse(out RewrittenStatement rewritten)
    {
        rewritten = default;
        return false;
    }

    private static string? FormMemberName(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax { Identifier.ValueText: var name } => name,
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name.Identifier.ValueText: var name } => name,
        _ => null,
    };

    /// <summary>
    /// <c>this.Cursor = Cursors.WaitCursor;</c> / <c>control.Cursor = Cursors.Hand;</c> - see
    /// <see cref="CursorCatalog"/>. Only a stock cursor: anything computed is a WinForms
    /// <c>Cursor</c> object, which Avalonia's is not.
    /// </summary>
    private static bool TryRewriteCursorAssignment(
        AssignmentExpressionSyntax assignment, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (!assignment.OperatorToken.IsKind(SyntaxKind.EqualsToken)
            || assignment.Right is not MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.ValueText: "Cursors" }, Name.Identifier.ValueText: var cursorName,
            }
            || !CursorCatalog.TryGetExpression(cursorName, out var cursor))
        {
            return false;
        }

        string? owner = assignment.Left switch
        {
            IdentifierNameSyntax { Identifier.ValueText: "Cursor" } when target.IsView => "",
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name.Identifier.ValueText: "Cursor" } when target.IsView => "",
            MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Cursor" } access
                when target.TryResolveControlField(access.Expression, out var field) && target.IsMappedElement(field) => $"{field}.",
            _ => null,
        };

        if (owner is null)
        {
            return false;
        }

        rewritten = new RewrittenStatement($"{owner}Cursor = {cursor};", RequiredUsings: ["Avalonia.Input"]);
        return true;
    }

    /// <summary>The part after `?.`, when it can be copied across unchanged.</summary>
    private static bool IsVerbatimBindingChain(ExpressionSyntax chain) => chain switch
    {
        MemberBindingExpressionSyntax => true,
        MemberAccessExpressionSyntax access => IsVerbatimBindingChain(access.Expression),
        InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0 } call => IsVerbatimBindingChain(call.Expression),
        _ => false,
    };

    /// <summary>
    /// `$"TrackBar value: {this.trackBar1.Value}"` - the literal parts pass through untouched and
    /// each hole is rewritten like any other expression, so one un-translatable hole rejects the
    /// whole string rather than producing a half-converted message.
    /// </summary>
    /// <remarks>
    /// The delimiters are taken from the original tokens rather than rebuilt, so verbatim
    /// (<c>$@"..."</c>) and raw (<c>$"""..."""</c>) forms survive, as does <c>{{</c> escaping
    /// inside the text. Alignment and format clauses (<c>{x,5:N2}</c>) are plain .NET and are
    /// copied verbatim.
    /// </remarks>
    private static bool TryRewriteInterpolatedString(
        InterpolatedStringExpressionSyntax interpolated, IRewriteTarget target, out string text)
    {
        text = "";
        var builder = new System.Text.StringBuilder(interpolated.StringStartToken.ToString());

        foreach (var content in interpolated.Contents)
        {
            switch (content)
            {
                case InterpolatedStringTextSyntax literalText:
                    builder.Append(literalText.ToString());
                    break;

                case InterpolationSyntax interpolation:
                    if (!TryRewriteExpression(interpolation.Expression, target, out var hole))
                    {
                        return false;
                    }

                    builder.Append('{').Append(hole)
                        .Append(interpolation.AlignmentClause?.ToString())
                        .Append(interpolation.FormatClause?.ToString())
                        .Append('}');
                    break;

                default:
                    return false;
            }
        }

        text = builder.Append(interpolated.StringEndToken.ToString()).ToString();
        return true;
    }

    private static bool TryRewriteMemberAccess(MemberAccessExpressionSyntax memberAccess, IRewriteTarget target, out string text)
    {
        // `comboBox1.Items.Count` - the same count on the same kind of list.
        if (memberAccess is { Name.Identifier.ValueText: "Count", Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Items" } countedItems }
            && target.TryResolveControlField(countedItems.Expression, out var countedField)
            && target.TryResolveListItems(countedField, out _))
        {
            text = $"{countedField}.Items.Count";
            return true;
        }

        // `this.isBusy` on a carried-over Form field.
        if (memberAccess is { Expression: ThisExpressionSyntax, Name.Identifier.ValueText: var ownFieldName }
            && target.IsPromotedField(ownFieldName))
        {
            text = ownFieldName;
            return true;
        }

        // `this.Text` / `dialog.Title` - checked first, so a local holding a View shadows a
        // same-named control field exactly as it would in the original.
        if (TryRewriteWindowPropertyRead(memberAccess, target, out text))
        {
            return true;
        }

        if (TryResolveControlProperty(memberAccess, target, forWrite: false, out text))
        {
            return true;
        }

        // `clockTimer.Enabled` on a Timer this run emits as a DispatcherTimer field.
        if (target.TryResolveControlField(memberAccess.Expression, out var timerField)
            && target.IsDispatcherTimerField(timerField)
            && DispatcherTimerMemberCatalog.TryGetRead(memberAccess.Name.Identifier.ValueText, out var timerMember))
        {
            text = $"{timerField}.{timerMember}";
            return true;
        }

        // `string.Empty`, `Math.PI`, `DateTime.Now`, ... - plain .NET, unchanged in Avalonia.
        if (IsSafeStaticReceiver(memberAccess.Expression, out _))
        {
            text = memberAccess.ToString();
            return true;
        }

        // `nameTextBox.Text.Length` - a member *of* a control property. Safe because every type
        // in BindablePropertyCatalog is a plain BCL type (string/bool/int/...), so anything
        // hanging off one is ordinary .NET rather than a WinForms API. The receiver goes through
        // the same read path as anywhere else, so it is null-guarded too.
        if (TryResolveControlProperty(memberAccess.Expression, target, forWrite: false, out var propertyAccess))
        {
            text = $"{propertyAccess}.{memberAccess.Name}";
            return true;
        }

        // `openFileDialog1.FileName` inside an inlined picker branch - the chosen item is a
        // pattern variable now, not a property of a dialog object that no longer exists.
        if (memberAccess.Expression is IdentifierNameSyntax or MemberAccessExpressionSyntax
            && target.TryResolveControlField(memberAccess.Expression, out var dialogField)
            && target.DialogSelections.TryGetValue(
                $"{dialogField}.{memberAccess.Name.Identifier.ValueText}", out var selection))
        {
            text = selection;
            return true;
        }

        // `e.NewValue`, `e.X`, ... - the handler's own EventArgs parameter.
        if (target.TryResolveEventArgsMember(memberAccess.Expression, memberAccess.Name.Identifier.ValueText, out var argsMember))
        {
            text = argsMember;
            return true;
        }

        // `DragDropEffects.Copy` - an enum both frameworks spell the same way.
        if (memberAccess.Expression is IdentifierNameSyntax { Identifier.ValueText: var enumTypeName }
            && PassThroughEnums.TryGetValue(enumTypeName, out var enumMembers)
            && enumMembers.Contains(memberAccess.Name.Identifier.ValueText))
        {
            text = $"{enumTypeName}.{memberAccess.Name.Identifier.ValueText}";
            return true;
        }

        // `backgroundWorker1.IsBusy` / `process1.StartInfo` - a member of a component this run
        // emits unchanged. Safe for the same reason members of a translated local are: the
        // object is the very same .NET type it was in WinForms, so everything hanging off it is
        // ordinary .NET. That is what makes a per-member catalog unnecessary here.
        if (TryRewriteComponentPath(memberAccess, target, out text))
        {
            return true;
        }

        // `text.Length` on a local. Same argument: a Value local can only hold what a
        // translatable expression produced, which is always a plain .NET value.
        if (memberAccess.Expression is IdentifierNameSyntax { Identifier.ValueText: var localName }
            && target.Locals.TryGet(localName, out var localKind)
            && localKind == LocalKind.Value)
        {
            text = $"{localName}.{memberAccess.Name}";
            return true;
        }

        text = "";
        return false;
    }

    /// <summary>
    /// A receiver that names one of the <see cref="SafeStaticReceivers"/>. Both spellings count:
    /// `int.Parse` parses as a predefined-type keyword, `Int32.Parse` as an identifier.
    /// </summary>
    private static bool IsSafeStaticReceiver(ExpressionSyntax expression, out string name)
    {
        name = expression switch
        {
            PredefinedTypeSyntax predefined => predefined.Keyword.ValueText,
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            _ => "",
        };

        return name.Length > 0 && SafeStaticReceivers.Contains(name);
    }

    /// <summary>
    /// A call used as a value: either on a safe BCL type (`int.Parse(...)`) or on something this
    /// rewriter already understands (`this.textBox1.Text.Trim()`).
    /// </summary>
    private static bool TryRewriteCallExpression(InvocationExpressionSyntax invocation, IRewriteTarget target, out string text)
    {
        text = "";

        if (TryRewriteDragDataQuery(invocation, target, out text))
        {
            return true;
        }

        // `if (checkedListBox1.GetItemChecked(0))` - the tick as a value.
        if (TrySplitInvocation(invocation, out var checkedReceiver, out var checkedMethod)
            && TryRewriteCheckedListItem(checkedReceiver, checkedMethod, invocation, target, out text))
        {
            return true;
        }

        // `comboBox1.Items.IndexOf(x)` / `.Contains(x)` - by value, so only on a list whose items
        // are the objects code put there.
        if (TrySplitInvocation(invocation, out var listReceiver, out var listMethod)
            && listMethod is "IndexOf" or "Contains"
            && listReceiver is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Items" } searchedItems
            && target.TryResolveControlField(searchedItems.Expression, out var searchedField)
            && target.TryResolveListItems(searchedField, out var searchedHasDesignerItems)
            && !searchedHasDesignerItems
            && TryRewriteArguments(invocation, target, out var searchArguments)
            && searchArguments.Count == 1)
        {
            text = $"{searchedField}.Items.{listMethod}({searchArguments[0]})";
            return true;
        }

        // `Format(x)` used as a value. A *synchronous* helper only: an awaited call inside a
        // larger expression would need precedence handling this rewriter deliberately avoids, so
        // an async helper is callable as a statement and nowhere else.
        if (TrySplitInvocation(invocation, out var helperReceiver, out var helperName)
            && (helperReceiver is null || helperReceiver is ThisExpressionSyntax)
            && target.TryResolveHelperCall(helperName, invocation.ArgumentList.Arguments.Count, out var helper)
            && !helper.IsAsync
            && TryRewriteArguments(invocation, target, out var helperArguments))
        {
            text = $"{helperName}({string.Join(", ", helperArguments)})";
            return true;
        }

        if (invocation.Expression is not MemberAccessExpressionSyntax { Name: var name } call)
        {
            return false;
        }

        string receiverText;
        if (IsSafeStaticReceiver(call.Expression, out var receiverName))
        {
            receiverText = receiverName;
        }
        else if (!TryRewriteExpression(call.Expression, target, out receiverText))
        {
            return false;
        }

        var arguments = new List<string>();
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            // A ref/out/named argument changes the call's meaning in ways this is not trying to
            // reason about.
            if (argument.NameColon is not null || !argument.RefKindKeyword.IsKind(SyntaxKind.None)
                || !TryRewriteExpression(argument.Expression, target, out var argumentText))
            {
                return false;
            }

            arguments.Add(argumentText);
        }

        text = $"{receiverText}.{name}({string.Join(", ", arguments)})";
        return true;
    }

    /// <summary>
    /// <c>errorProvider1.SetError(control, "message")</c> - the WinForms validation idiom, onto the
    /// bundled <c>ErrorProviderFallback</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The only translation whose result is a <em>static</em> call on a fallback type. Everywhere
    /// else a fallback is something the AXAML instantiates and the handler then talks to; here the
    /// WinForms component has no element at all, and its Avalonia counterpart is an attached
    /// property set from outside - so the instance call becomes a static one. That is also why it
    /// cannot live in <see cref="ControlMethodCatalog"/>, which names members of the *target*
    /// control.
    /// </para>
    /// <para>
    /// Like <c>MessageBox.Show</c>, this pulls a bundled template in from a <em>handler body</em>
    /// rather than from an element, which is what <c>RequiredFallbackKeys</c> exists for.
    /// </para>
    /// </remarks>
    private static bool TryRewriteSetError(
        InvocationExpressionSyntax invocation,
        ExpressionSyntax? receiver,
        string methodName,
        IRewriteTarget target,
        out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (methodName != "SetError"
            || receiver is null
            || !target.TryResolveControlField(receiver, out var providerField)
            || !target.TryResolveFallbackTemplate(providerField, out var templateKey)
            || templateKey != "ErrorProviderFallback"
            || invocation.ArgumentList.Arguments is not [{ Expression: var controlArgument }, { Expression: var messageArgument }]
            // The first argument has to be a control the AXAML actually names, or there is no
            // field on the generated View to hand the fallback.
            || !target.TryResolveControlField(controlArgument, out var controlField)
            || !target.IsMappedElement(controlField)
            || !TryRewriteExpression(messageArgument, target, out var message))
        {
            return false;
        }

        rewritten = new RewrittenStatement(
            $"ErrorProviderFallback.SetError({controlField}, {message});",
            RequiredFallbackKeys: ["ErrorProviderFallback"]);
        return true;
    }

    /// <summary>`isBusy` or `this.isBusy` - the Form's own field, written either way.</summary>
    private static string? FormFieldNameOf(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name.Identifier.ValueText: var name } => name,
        _ => null,
    };

    /// <summary>
    /// A member path rooted at a non-visual component field - <c>process1.StartInfo.FileName</c>
    /// as readily as <c>worker1.IsBusy</c>. The path survives verbatim; only the `this.` and the
    /// field name at the root are resolved.
    /// </summary>
    private static bool TryRewriteComponentPath(ExpressionSyntax expression, IRewriteTarget target, out string text)
    {
        text = "";

        if (expression is not MemberAccessExpressionSyntax memberAccess)
        {
            // The root itself: `worker1` or `this.worker1`.
            return target.TryResolveControlField(expression, out text) && target.IsComponentField(text);
        }

        if (target.TryResolveControlField(memberAccess, out var rootField) && target.IsComponentField(rootField))
        {
            text = rootField;
            return true;
        }

        if (!TryRewriteComponentPath(memberAccess.Expression, target, out var receiver))
        {
            return false;
        }

        text = $"{receiver}.{memberAccess.Name}";
        return true;
    }

    /// <summary>`this.label1.Text` / `label1.Text` resolved to whatever it is on the target side.</summary>
    private static bool TryResolveControlProperty(
        ExpressionSyntax expression, IRewriteTarget target, bool forWrite, out string text)
    {
        text = "";

        if (expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: var propertyName } access)
        {
            return false;
        }

        // `dialog.EnteredText` - a property of another converted View, on a local holding one.
        // Before the control branch, because such a local is not a control field at all.
        if (access.Expression is IdentifierNameSyntax { Identifier.ValueText: var localName }
            && target.Locals.TryGetBinding(localName, out var binding)
            && binding is { Kind: LocalKind.FormView, WinFormsTypeName: { } viewTypeName })
        {
            if (!target.TryResolveViewProperty(viewTypeName, propertyName, forWrite))
            {
                return false;
            }

            text = $"{localName}.{propertyName}";
            return true;
        }

        if (!target.TryResolveControlField(access.Expression, out var fieldName)
            && !target.TryResolveVendorControlField(access.Expression, out fieldName))
        {
            return false;
        }

        // `notifyIcon1.Visible` - the NotifyIcon has no element of its own, but the App this run
        // generates exposes the TrayIcon it became. Before the control branch, because the field
        // is a component rather than a control and the catalog knows nothing about it.
        if (target.TryResolveTrayIconAccessor(fieldName, propertyName, out text))
        {
            return true;
        }

        return target.TryResolveProperty(fieldName, propertyName, forWrite, out text);
    }

    /// <summary>
    /// Drops a trailing null-forgiving `!`. The operator asserts something about the *WinForms*
    /// expression's nullability, and the translated expression is a different one whose
    /// nullability this converter decides itself - it null-guards the reads that need it.
    /// </summary>
    private static ExpressionSyntax StripSuppression(ExpressionSyntax expression) =>
        expression is PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } suppression
            ? StripSuppression(suppression.Operand)
            : expression;

    /// <summary>
    /// Translates every argument of a call, refusing the whole thing if one does not translate or
    /// carries a modifier this rewriter is not reasoning about.
    /// </summary>
    private static bool TryRewriteArguments(
        InvocationExpressionSyntax invocation, IRewriteTarget target, out List<string> arguments)
    {
        arguments = [];

        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            if (argument.NameColon is not null
                || !argument.RefKindKeyword.IsKind(SyntaxKind.None)
                || !TryRewriteExpression(argument.Expression, target, out var text))
            {
                return false;
            }

            arguments.Add(text);
        }

        return true;
    }

    /// <summary>Splits `a.B(...)` into receiver `a` and name `B`; `B(...)` yields a null receiver.</summary>
    private static bool TrySplitInvocation(
        InvocationExpressionSyntax invocation, out ExpressionSyntax? receiver, out string methodName)
    {
        switch (invocation.Expression)
        {
            case MemberAccessExpressionSyntax { Name.Identifier.ValueText: var name } access:
                receiver = access.Expression;
                methodName = name;
                return true;
            case IdentifierNameSyntax identifier:
                receiver = null;
                methodName = identifier.Identifier.ValueText;
                return true;
            default:
                receiver = null;
                methodName = "";
                return false;
        }
    }
}
