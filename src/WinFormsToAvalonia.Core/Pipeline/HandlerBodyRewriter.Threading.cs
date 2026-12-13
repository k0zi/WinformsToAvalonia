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
/// <c>InvokeRequired</c>/<c>Invoke</c>/<c>BeginInvoke</c> marshalling onto the UI thread.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    /// <summary>
    /// Whether <paramref name="receiver"/> names something that owns the UI thread in the View:
    /// the View itself (<c>this</c>, or nothing), or one of its controls.
    /// </summary>
    private static bool IsUiThreadOwner(ExpressionSyntax? receiver, IRewriteTarget target) =>
        target.IsView
        && (receiver is null or ThisExpressionSyntax
            || (target.TryResolveControlField(receiver, out var field) && target.IsMappedElement(field)));

    /// <summary>
    /// <c>InvokeRequired</c> / <c>this.InvokeRequired</c> / <c>control.InvokeRequired</c> as
    /// <c>(!Dispatcher.UIThread.CheckAccess())</c>.
    /// </summary>
    /// <remarks>
    /// Every control of a WinForms form shares its thread, and every Avalonia control shares the
    /// one UI dispatcher - so whichever control the original asked, the question is the same.
    /// </remarks>
    private static bool TryRewriteInvokeRequired(ExpressionSyntax expression, IRewriteTarget target, out string text)
    {
        text = "";

        var isInvokeRequired = expression switch
        {
            IdentifierNameSyntax { Identifier.ValueText: "InvokeRequired" } =>
                !target.Locals.TryGet("InvokeRequired", out _) && IsUiThreadOwner(null, target),
            MemberAccessExpressionSyntax { Name.Identifier.ValueText: "InvokeRequired" } access =>
                IsUiThreadOwner(access.Expression, target),
            _ => false,
        };

        if (!isInvokeRequired)
        {
            return false;
        }

        target.Requirements.RequiredUsings.Add("Avalonia.Threading");
        text = "(!Dispatcher.UIThread.CheckAccess())";
        return true;
    }

    /// <summary>
    /// <c>this.Invoke(...)</c> / <c>BeginInvoke(...)</c> on the View or one of its controls, as
    /// <c>Dispatcher.UIThread.Invoke(...)</c> / <c>Post(...)</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The same contract on both sides: <c>Invoke</c> runs the delegate on the UI thread and waits
    /// (synchronously, when already on it), <c>BeginInvoke</c> queues it and returns. The delegate
    /// is rebuilt as a lambda, because WinForms took any <c>Delegate</c> while Avalonia takes an
    /// <c>Action</c>: the shapes accepted are a parameterless lambda or anonymous method (bare,
    /// cast, or wrapped in <c>new MethodInvoker(...)</c>/<c>new Action(...)</c>), whose body must
    /// translate <em>whole</em> - it runs somewhere else, so there is no place for a remainder -
    /// and a helper method that became real code, with the arguments WinForms passed after it
    /// (bare, or as the <c>new object[] { ... }</c> the <c>params</c> parameter collects).
    /// </para>
    /// <para>
    /// Not accepted: a delegate held in a local first, a lambda with parameters, and a body that
    /// would have to await - none of which has a translation as direct as these.
    /// </para>
    /// </remarks>
    private static bool TryRewriteUiThreadMarshal(
        ExpressionSyntax? receiver,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (methodName is not ("Invoke" or "BeginInvoke")
            || !IsUiThreadOwner(receiver, target)
            // A method of the Form's own by that name is the one being called.
            || (receiver is null && target.TryResolveHelperCall(methodName, invocation.ArgumentList.Arguments.Count, out _))
            || invocation.ArgumentList.Arguments.Count == 0
            || invocation.ArgumentList.Arguments.Any(a => a.NameColon is not null || !a.RefKindKeyword.IsKind(SyntaxKind.None)))
        {
            return false;
        }

        // `Invoke(d, new object[] { a, b })` passes the arguments the params array collected.
        var extra = invocation.ArgumentList.Arguments.Skip(1).Select(a => a.Expression).ToList();
        var packed = extra switch
        {
            [ArrayCreationExpressionSyntax { Initializer.Expressions: var explicitItems }] => explicitItems,
            [ImplicitArrayCreationExpressionSyntax { Initializer.Expressions: var implicitItems }] => implicitItems,
            _ => (SeparatedSyntaxList<ExpressionSyntax>?)null,
        };
        if (packed is { } items)
        {
            extra = [.. items];
        }

        if (!TryRewriteMarshalledDelegate(invocation.ArgumentList.Arguments[0].Expression, extra, target, out var lambda))
        {
            return false;
        }

        var dispatcherMethod = methodName == "Invoke" ? "Invoke" : "Post";
        rewritten = new RewrittenStatement(
            $"Dispatcher.UIThread.{dispatcherMethod}({lambda});", RequiredUsings: ["Avalonia.Threading"]);
        return true;
    }

    private static bool TryRewriteMarshalledDelegate(
        ExpressionSyntax expression, IReadOnlyList<ExpressionSyntax> arguments, IRewriteTarget target, out string lambda)
    {
        lambda = "";

        // `(MethodInvoker)X`, `new MethodInvoker(X)`, `new Action<string>(X)` - the delegate type
        // only ever said what X's signature was; the lambda built below says it again.
        while (true)
        {
            switch (expression)
            {
                case CastExpressionSyntax cast:
                    expression = cast.Expression;
                    continue;
                case ParenthesizedExpressionSyntax parenthesized:
                    expression = parenthesized.Expression;
                    continue;
                case ObjectCreationExpressionSyntax { ArgumentList.Arguments: [{ Expression: var wrapped }], Initializer: null }:
                    expression = wrapped;
                    continue;
            }

            break;
        }

        // A helper that became real code, called with the arguments WinForms forwarded to it.
        if (expression is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }
            && FormMemberName(expression) is { } helperName
            && target.TryResolveHelperCall(helperName, arguments.Count, out var helper)
            && !helper.IsAsync)
        {
            var argumentTexts = new List<string>();
            foreach (var argument in arguments)
            {
                if (!TryRewriteExpression(argument, target, out var argumentText))
                {
                    return false;
                }

                argumentTexts.Add(argumentText);
            }

            lambda = $"() => {helperName}({string.Join(", ", argumentTexts)})";
            return true;
        }

        if (arguments.Count > 0)
        {
            return false;
        }

        CSharpSyntaxNode? body = expression switch
        {
            ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: 0, AsyncKeyword.RawKind: 0 } parenthesizedLambda =>
                parenthesizedLambda.Body,
            AnonymousMethodExpressionSyntax { ParameterList: null or { Parameters.Count: 0 }, AsyncKeyword.RawKind: 0 } anonymous =>
                anonymous.Body,
            _ => null,
        };

        var snapshot = target.Requirements.Snapshot();
        RewrittenStatement translated;
        var ok = body switch
        {
            BlockSyntax block => TryRewriteBlock(block, target, out translated),
            AssignmentExpressionSyntax assignment => TryRewriteAssignment(assignment, target, out translated),
            InvocationExpressionSyntax call => TryRewriteInvocation(call, target, out translated),
            _ => Refuse(out translated),
        };

        // The delegate runs on its own: nothing in it can be awaited by the method around it.
        if (!ok || translated.RequiresAsync || (target.Requirements.RequiresAsync && !snapshot.Async))
        {
            target.Requirements.Restore(snapshot);
            return false;
        }

        var indented = string.Join("\n", translated.Text.Split('\n').Select(line => line.Length == 0 ? line : "    " + line));
        lambda = $"() =>\n{{\n{indented}\n}}";
        return true;
    }
}
