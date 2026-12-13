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
/// <c>MessageBox.Show</c> and the <c>DialogResult</c> comparisons around it - two-button and Yes/No/Cancel.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    /// <summary>
    /// `MessageBox.Show(...)` has no Avalonia equivalent, so it maps to the bundled
    /// MessageBoxFallback - which is a dialog, and therefore async. Only the two argument shapes
    /// whose meaning is unambiguous are taken; the overloads carrying buttons/icons/defaults
    /// would need a return value the caller usually inspects, so they stay for a human.
    /// </summary>
    private static bool TryRewriteMessageBox(
        InvocationExpressionSyntax invocation, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        IEnumerable<ArgumentSyntax> arguments = invocation.ArgumentList.Arguments;

        // `MessageBox.Show(this, text, caption)`: the owner overloads put the form first, and
        // the translated call supplies its own owner. Only a literal `this` is stripped - that is
        // what makes the arity unambiguous, since `Show(text, caption)` and `Show(owner, text)`
        // are otherwise the same shape, as are `Show(owner, text, caption)` and
        // `Show(text, caption, buttons)`. The buttons overloads return a DialogResult the caller
        // branches on, and must keep being refused.
        if (invocation.ArgumentList.Arguments is [{ Expression: ThisExpressionSyntax }, ..])
        {
            arguments = arguments.Skip(1);
        }

        var rewrittenArguments = new List<string>();
        foreach (var argument in arguments)
        {
            if (!TryRewriteExpression(argument.Expression, target, out var text))
            {
                return false;
            }

            rewrittenArguments.Add(text);
        }

        if (rewrittenArguments.Count is not (1 or 2))
        {
            return false;
        }

        var caption = rewrittenArguments.Count == 2 ? rewrittenArguments[1] : "\"\"";
        rewritten = new RewrittenStatement(
            $"await MessageBoxFallback.ShowAsync(this, {rewrittenArguments[0]}, {caption});",
            RequiredFallbackKeys: ["MessageBoxFallback"],
            RequiresAsync: true);
        return true;
    }

    /// <summary>
    /// The WinForms modal-dialog idiom: `if (new SettingsForm().ShowDialog(this) == DialogResult.OK)`.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Avalonia's <c>ShowDialog&lt;T&gt;</c> returns whatever the dialog passed to
    /// <c>Close(result)</c>, and a converted dialog closes with a <c>bool</c> - see
    /// <c>FormMigrationPlanner.PlanDialogResultButtons</c>, which synthesizes that from the
    /// designer-set <c>DialogResult</c>. So the whole comparison collapses into the awaited call,
    /// negated when the test was for Cancel.
    /// </para>
    /// <para>
    /// Only OK and Cancel are taken. A three-way Yes/No/Cancel dialog cannot be expressed as a
    /// bool, and inventing a wider result type would change what the converted dialog returns.
    /// </para>
    /// </remarks>
    private static bool TryRewriteDialogResultComparison(
        BinaryExpressionSyntax comparison, IRewriteTarget target, out string text)
    {
        text = "";

        var isEquals = comparison.IsKind(SyntaxKind.EqualsExpression);
        if ((!isEquals && !comparison.IsKind(SyntaxKind.NotEqualsExpression)) || !target.ReachesWindow)
        {
            return false;
        }

        // Either order: `dlg.ShowDialog() == DialogResult.OK` or the reverse.
        var (call, expected) = comparison.Left is InvocationExpressionSyntax leftCall
            ? (leftCall, comparison.Right)
            : comparison.Right is InvocationExpressionSyntax rightCall ? (rightCall, comparison.Left) : (null, null);

        if (call is null
            || expected is not MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.ValueText: "DialogResult" },
                Name.Identifier.ValueText: var resultName,
            }
            || resultName is not ("OK" or "Cancel")
            || !TryResolveShowDialogTarget(call, target, out var viewExpression, out var viewNamespace))
        {
            return false;
        }

        // `== OK` and `!= Cancel` both mean "the user accepted"; the other two mean the opposite.
        var meansAccepted = isEquals == (resultName == "OK");

        target.Requirements.RequiresAsync = true;
        if (viewNamespace is not null)
        {
            target.Requirements.RequiredUsings.Add(viewNamespace);
        }

        text = $"{(meansAccepted ? "" : "!")}await {viewExpression}.ShowDialog<bool>({target.WindowExpression})";
        return true;
    }

    /// <summary>
    /// The two-button <c>MessageBox</c> overloads, whose result the caller branches on:
    /// <c>MessageBox.Show(text, caption, MessageBoxButtons.YesNo) == DialogResult.No</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Structurally the same translation as the converted-dialog contract above, and it works for
    /// the same reason: the whole comparison collapses into one awaited call returning a bool,
    /// because the dialog on the other end is one this repo ships and can therefore be given that
    /// return type. Neither operand means anything on its own, which is why it has to be matched
    /// as a comparison rather than as a call.
    /// </para>
    /// <para>
    /// Only the two-way overloads. <c>YesNoCancel</c> and <c>AbortRetryIgnore</c> have no bool
    /// answer, and widening the result would change what every bundled dialog returns - the same
    /// argument that keeps <c>ShowDialog&lt;bool&gt;</c> two-valued. The icon overloads are out
    /// too: the bundled dialog draws no icon, so accepting them would silently drop a cue the
    /// original showed.
    /// </para>
    /// </remarks>
    private static bool TryRewriteMessageBoxComparison(
        BinaryExpressionSyntax comparison, IRewriteTarget target, out string text)
    {
        text = "";

        var isEquals = comparison.IsKind(SyntaxKind.EqualsExpression);
        if ((!isEquals && !comparison.IsKind(SyntaxKind.NotEqualsExpression)) || !target.AllowsWindowApis)
        {
            return false;
        }

        var (call, expected) = comparison.Left is InvocationExpressionSyntax leftCall
            ? (leftCall, comparison.Right)
            : comparison.Right is InvocationExpressionSyntax rightCall ? (rightCall, comparison.Left) : (null, null);

        if (call is null
            || call.Expression is not MemberAccessExpressionSyntax
            {
                Name.Identifier.ValueText: "Show",
            } showAccess
            || !MessageBoxReceivers.IsMessageBox(showAccess.Expression)
            || expected is not MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.ValueText: "DialogResult" },
                Name.Identifier.ValueText: var resultName,
            })
        {
            return false;
        }

        // The owner overloads put the form first, and the translated call supplies its own owner.
        var arguments = call.ArgumentList.Arguments;
        if (arguments is [{ Expression: ThisExpressionSyntax }, ..])
        {
            arguments = SyntaxFactory.SeparatedList(arguments.Skip(1));
        }

        if (arguments is not [{ Expression: var textArgument }, { Expression: var captionArgument }, { Expression: var buttonsArgument }]
            || buttonsArgument is not MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.ValueText: "MessageBoxButtons" },
                Name.Identifier.ValueText: var buttonsName,
            }
            || !MessageBoxAnswers.TryGetValue(buttonsName, out var answer)
            || (resultName != answer.AcceptedResult && resultName != answer.RejectedResult)
            || !TryRewriteExpression(textArgument, target, out var messageText)
            || !TryRewriteExpression(captionArgument, target, out var caption))
        {
            return false;
        }

        // `== Yes` and `!= No` both mean "the user accepted"; the other two mean the opposite.
        var meansAccepted = isEquals == (resultName == answer.AcceptedResult);

        target.Requirements.RequiresAsync = true;
        target.Requirements.RequiredFallbackKeys.Add("MessageBoxFallback");

        text = $"{(meansAccepted ? "" : "!")}await MessageBoxFallback.{answer.MethodName}(this, {messageText}, {caption})";
        return true;
    }

    /// <summary>The <c>MessageBoxButtons</c> values with a two-valued answer, and nothing else.</summary>
    /// <summary>The three answers of a <c>YesNoCancel</c> box, as the bundled dialog's <c>bool?</c>.</summary>
    private static readonly IReadOnlyDictionary<string, string> YesNoCancelValues = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Yes"] = "true",
        ["No"] = "false",
        ["Cancel"] = "null",
    };

    /// <summary>
    /// <c>MessageBox.Show(text, caption, MessageBoxButtons.YesNoCancel)</c> (with or without a leading
    /// <c>this</c> owner) as the awaited bundled dialog.
    /// </summary>
    private static bool TryRewriteYesNoCancelCall(ExpressionSyntax expression, IRewriteTarget target, out string text)
    {
        text = "";
        if (!target.AllowsWindowApis
            || !target.AllowsAsync
            || expression is not InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax
                {
                    Name.Identifier.ValueText: "Show",
                } showAccess,
            } call
            || !MessageBoxReceivers.IsMessageBox(showAccess.Expression))
        {
            return false;
        }

        var arguments = call.ArgumentList.Arguments;
        if (arguments is [{ Expression: ThisExpressionSyntax }, ..])
        {
            arguments = SyntaxFactory.SeparatedList(arguments.Skip(1));
        }

        if (arguments is not [{ Expression: var textArgument }, { Expression: var captionArgument }, { Expression: var buttonsArgument }]
            || buttonsArgument is not MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.ValueText: "MessageBoxButtons" },
                Name.Identifier.ValueText: "YesNoCancel",
            }
            || !TryRewriteExpression(textArgument, target, out var messageText)
            || !TryRewriteExpression(captionArgument, target, out var caption))
        {
            return false;
        }

        target.Requirements.RequiresAsync = true;
        target.Requirements.RequiredFallbackKeys.Add("MessageBoxFallback");
        text = $"await MessageBoxFallback.ShowYesNoCancelAsync(this, {messageText}, {caption})";
        return true;
    }

    /// <summary>A YesNoCancel answer - asked right here, or kept in an answer local.</summary>
    private static bool TryRewriteYesNoCancelOperand(ExpressionSyntax expression, IRewriteTarget target, out string text)
    {
        if (StripParentheses(expression) is IdentifierNameSyntax { Identifier.ValueText: var name }
            && target.Locals.TryGet(name, out var kind)
            && kind == LocalKind.YesNoCancelAnswer)
        {
            text = name;
            return true;
        }

        return TryRewriteYesNoCancelCall(StripParentheses(expression), target, out text);
    }

    /// <summary>The <c>bool?</c> a <c>DialogResult.X</c> stands for, when X is one of the three answers.</summary>
    private static bool TryReadYesNoCancelValue(ExpressionSyntax expression, out string value)
    {
        value = "";
        return StripParentheses(expression) is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.ValueText: "DialogResult" },
                Name.Identifier.ValueText: var member,
            }
            && YesNoCancelValues.TryGetValue(member, out value!);
    }

    /// <summary><c>answer == DialogResult.Yes</c> as <c>answer == true</c>, either operand order.</summary>
    private static bool TryRewriteYesNoCancelComparison(BinaryExpressionSyntax comparison, IRewriteTarget target, out string text)
    {
        text = "";
        if (!comparison.IsKind(SyntaxKind.EqualsExpression) && !comparison.IsKind(SyntaxKind.NotEqualsExpression))
        {
            return false;
        }

        foreach (var (answerSide, constantSide) in new[] { (comparison.Left, comparison.Right), (comparison.Right, comparison.Left) })
        {
            if (TryReadYesNoCancelValue(constantSide, out var value)
                && TryRewriteYesNoCancelOperand(answerSide, target, out var answer))
            {
                text = $"{answer} {comparison.OperatorToken} {value}";
                return true;
            }
        }

        return false;
    }

    private static readonly IReadOnlyDictionary<string, (string MethodName, string AcceptedResult, string RejectedResult)> MessageBoxAnswers =
        new Dictionary<string, (string, string, string)>(StringComparer.Ordinal)
        {
            ["YesNo"] = ("ShowYesNoAsync", "Yes", "No"),
            ["OKCancel"] = ("ShowOkCancelAsync", "OK", "Cancel"),
        };

    /// <summary>
    /// The `X` of `X.ShowDialog(...)`, when X is a converted Form - either freshly constructed or
    /// a local already holding its View.
    /// </summary>
    private static bool TryResolveShowDialogTarget(
        InvocationExpressionSyntax call, IRewriteTarget target, out string viewExpression, out string? viewNamespace)
    {
        viewExpression = "";
        viewNamespace = null;

        if (call.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ShowDialog" } access
            || call.ArgumentList.Arguments.Count > 1)
        {
            return false;
        }

        switch (access.Expression)
        {
            case ObjectCreationExpressionSyntax { ArgumentList: null or { Arguments.Count: 0 } } creation
                when target.TryResolveFormView(RoslynTypeNameHelper.GetSimpleTypeName(creation.Type), out var view):
                viewExpression = $"new {view.ViewClassName}()";
                viewNamespace = view.ViewNamespace;
                return true;

            case IdentifierNameSyntax { Identifier.ValueText: var localName }
                when target.Locals.TryGet(localName, out var kind) && kind == LocalKind.FormView:
                viewExpression = localName;
                return true;

            default:
                return false;
        }
    }
}
