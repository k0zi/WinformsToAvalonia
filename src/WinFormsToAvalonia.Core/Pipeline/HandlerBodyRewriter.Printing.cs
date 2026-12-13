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
/// The print family: <c>Print</c>/preview calls and the <c>PrintDialog</c> branch.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    /// <summary>
    /// The three WinForms print calls that have a bundled counterpart, and what each becomes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// None of these is printing, and the templates say so. Avalonia has no printing API at all;
    /// what it has is a way to draw a page, so a <c>PrintDocument</c> becomes a page that is really
    /// drawn - by the handler the original wrote - and then previewed, laid out, or written to a
    /// file the user picks. Sending it to a printer is what is left for a library.
    /// </para>
    /// <para>
    /// A dialog resolves its document from the designer's <c>Document</c> property, so nothing is
    /// inferred from the handler.
    /// </para>
    /// </remarks>
    private static bool TryRewritePrintCall(
        ExpressionSyntax? receiver,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (receiver is null
            || !target.AllowsWindowApis
            || !target.TryResolveControlField(receiver, out var fieldName)
            || !target.TryResolveControlTypeName(fieldName, out var typeName)
            || !target.TryResolvePrintDocument(fieldName, out var documentField))
        {
            return false;
        }

        // `printDocument1.Print();` - render the page and write it where the user says.
        if (typeName == "PrintDocument" && methodName == "Print" && invocation.ArgumentList.Arguments.Count == 0)
        {
            rewritten = new RewrittenStatement(
                $"await {documentField}.PrintAsync(this);",
                RequiredFallbackKeys: ["PrintDocumentFallback"],
                RequiresAsync: true);
            return true;
        }

        if (methodName != "ShowDialog" || invocation.ArgumentList.Arguments.Count > 1)
        {
            return false;
        }

        // `printPreviewDialog1.ShowDialog(this);` / `pageSetupDialog1.ShowDialog(this);`
        var templateKey = typeName switch
        {
            "PrintPreviewDialog" => "PrintPreviewDialogFallback",
            "PageSetupDialog" => "PageSetupDialogFallback",
            _ => null,
        };

        if (templateKey is null)
        {
            return false;
        }

        rewritten = new RewrittenStatement(
            $"await {templateKey}.ShowAsync(this, {documentField});",
            RequiredFallbackKeys: [templateKey, "PrintDocumentFallback"],
            RequiresAsync: true);
        return true;
    }

    /// <summary>
    /// <c>if (printDialog1.ShowDialog(this) == DialogResult.OK) { printDocument1.Print(); }</c> -
    /// the one shape a <c>PrintDialog</c> has, translated whole.
    /// </summary>
    /// <remarks>
    /// A whole-statement rewrite rather than two independent ones, because there is no
    /// statement-level answer: a PrintDialog chose a printer, and there is no printer to choose.
    /// What replaces it is the destination picker inside <c>PrintAsync</c> - so the dialog does not
    /// vanish, it moves into the call the branch was guarding. Matched narrowly: the branch has to
    /// be exactly one <c>Print()</c> on a document, or this refuses and the prefix rule leaves the
    /// whole handler alone.
    /// </remarks>
    private static bool TryRewritePrintDialogIf(
        IfStatementSyntax ifStatement, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (ifStatement.Else is not null
            || !target.AllowsWindowApis
            || ifStatement.Condition is not BinaryExpressionSyntax comparison
            || !TryMatchShowDialogOkComparison(comparison, SyntaxKind.EqualsExpression, out var call)
            || !target.TryResolveControlField(call.Expression, out var dialogField)
            || !target.TryResolveControlTypeName(dialogField, out var dialogType)
            || dialogType != "PrintDialog")
        {
            return false;
        }

        var body = ifStatement.Statement is BlockSyntax { Statements: [{ } only] } ? only : ifStatement.Statement;

        if (body is not ExpressionStatementSyntax
            {
                Expression: InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Print" } print,
                    ArgumentList.Arguments.Count: 0,
                },
            }
            || !target.TryResolveControlField(print.Expression, out var documentField)
            || !target.TryResolveControlTypeName(documentField, out var documentType)
            || documentType != "PrintDocument")
        {
            return false;
        }

        rewritten = new RewrittenStatement(
            $"await {documentField}.PrintAsync(this);",
            RequiredFallbackKeys: ["PrintDocumentFallback"],
            RequiresAsync: true);
        return true;
    }
}
