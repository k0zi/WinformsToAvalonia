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
/// File and visual dialogs opened from a handler: the <c>ShowDialog() == OK</c> guards and branches, and the seed assignments a dialog absorbs.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    /// <summary>
    /// An <c>if</c> whose condition and every branch translate. Braces are always emitted, even
    /// where the original had none, so a rewritten branch can never change what the `else` binds to.
    /// </summary>
    /// <summary>
    /// `if (openFileDialog1.ShowDialog(this) == DialogResult.OK) { ... openFileDialog1.FileName ... }`
    /// - the one translation in this rewriter that changes an expression's *shape* rather than
    /// re-spelling it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Avalonia has no dialog object to ask afterwards: the picker returns the selection itself.
    /// A list pattern keeps that inline - <c>is [var f, ..]</c> both tests for a selection and
    /// binds it - so no statement has to be inserted before the `if`, and the binding is scoped
    /// exactly to the branch that used to read the dialog's property.
    /// </para>
    /// <para>
    /// The picker is opened with default options: the designer's `Filter` string would have to be
    /// parsed into `FileTypeFilter` entries, and getting that subtly wrong is worse than leaving
    /// it out. Only the path property is translated, not `FileNames` (multi-select) or the
    /// dialogs with no Avalonia equivalent at all (Color/Font/Print).
    /// </para>
    /// </remarks>
    /// <summary>
    /// <c>dlg.ShowDialog() == DialogResult.OK</c>, in either operand order.
    /// </summary>
    /// <remarks>
    /// Extracted because both dialog families spelled the same eighteen lines out separately, and
    /// both accepted only one operand order - while the form-navigation matcher next door
    /// (<see cref="TryMatchDialogResultCondition"/>) has always read both. That asymmetry was
    /// forgetfulness rather than a decision: <c>DialogResult.OK == dlg.ShowDialog()</c> is
    /// textually different and means exactly the same thing.
    /// </remarks>
    /// <param name="expectedKind">
    /// <c>EqualsExpression</c> for the <c>if (ok) { ... }</c> shape,
    /// <c>NotEqualsExpression</c> for the guard clause that returns instead.
    /// </param>
    private static bool TryMatchShowDialogOkComparison(
        BinaryExpressionSyntax comparison, SyntaxKind expectedKind, out MemberAccessExpressionSyntax call)
    {
        call = null!;

        if (!comparison.IsKind(expectedKind))
        {
            return false;
        }

        var (dialogSide, resultSide) = IsDialogResultOk(comparison.Right)
            ? (comparison.Left, comparison.Right)
            : (comparison.Right, comparison.Left);

        if (!IsDialogResultOk(resultSide)
            || dialogSide is not InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ShowDialog" } showDialog,
            } invocation
            || invocation.ArgumentList.Arguments.Count > 1)
        {
            return false;
        }

        call = showDialog;
        return true;
    }

    private static bool IsDialogResultOk(ExpressionSyntax expression) =>
        expression is MemberAccessExpressionSyntax
        {
            Expression: IdentifierNameSyntax { Identifier.ValueText: "DialogResult" },
            Name.Identifier.ValueText: "OK",
        };

    /// <summary>
    /// The guard-clause dialog shape: <c>if (dlg.ShowDialog() != DialogResult.OK) { return; }</c>
    /// followed by the rest of the handler.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Equivalent for a reason worth stating, because the rest of this class refuses anything that
    /// needs a value to outlive the statement that produced it: C# definite assignment guarantees
    /// the picked value is assigned at every statement the guard falls through to, because the
    /// then-branch is an unconditional <c>return</c>. So <c>is not { } colour</c> followed by a
    /// return leaves <c>colour</c> usable for the remainder of the body, and the compiler is the
    /// thing enforcing it rather than this rewriter.
    /// </para>
    /// <para>
    /// Matched only at the top level of the body, and that is what keeps it small.
    /// <see cref="IRewriteTarget.DialogSelections"/> is otherwise scoped to a branch by an
    /// add/<c>finally</c>-remove pair; a guard needs the selection to live for the rest of the
    /// enclosing block, and at the top level "the rest of the block" is "the rest of the body", so
    /// the entry is simply added and never removed. Inside a nested block it would leak into
    /// statements that come after that block, so there it refuses.
    /// </para>
    /// <para>
    /// The then-branch must be exactly a bare <c>return;</c> - not a return with a value, not a
    /// return plus a log line, and no <c>else</c>. Anything more and the branch is doing work that
    /// would have to be translated too, at which point this is not a guard.
    /// </para>
    /// </remarks>
    private static bool TryRewriteDialogGuard(
        StatementSyntax statement, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (!target.AllowsWindowApis
            || statement is not IfStatementSyntax { Else: null } ifStatement
            || ifStatement.Condition is not BinaryExpressionSyntax comparison
            || !TryMatchShowDialogOkComparison(comparison, SyntaxKind.NotEqualsExpression, out var call)
            || !IsBareReturn(ifStatement.Statement)
            || !target.TryResolveControlField(call.Expression, out var dialogField))
        {
            return false;
        }

        string opener;
        string variableName;
        string selectionKey;
        string selectionValue;
        var parts = new List<RewrittenStatement>();

        if (target.TryResolveFileDialog(dialogField, out var kind))
        {
            variableName = $"{dialogField}{kind.SelectionSuffix}";
            selectionKey = $"{dialogField}.{kind.PathMemberName}";
            selectionValue = $"{variableName}.Path.LocalPath";
            opener =
                $"if (await {target.StorageProviderExpression}.{kind.PickerMethodName}({target.FileDialogOptionsExpression(dialogField, kind)}) is not "
                + string.Format(CultureInfo.InvariantCulture, kind.SelectionPattern, variableName) + ")";
            target.Requirements.RequiredUsings.Add("Avalonia.Platform.Storage");
        }
        else if (target.TryResolveComponentTypeName(dialogField, out var componentType)
            && VisualDialogs.TryGetValue(componentType, out var dialog))
        {
            variableName = $"{dialogField}{dialog.ResultMember}";
            selectionKey = $"{dialogField}.{dialog.ResultMember}";
            selectionValue = variableName;
            opener = $"if (await {dialog.TemplateKey}.ShowAsync(this{TakeSeedArgument(dialogField, target)}) is not {{ }} {variableName})";
            parts.Add(new RewrittenStatement("", RequiredFallbackKeys: [dialog.TemplateKey]));
        }
        else
        {
            return false;
        }

        // Never removed - see the remarks. The statements after the guard are exactly the ones
        // entitled to name it.
        target.DialogSelections[selectionKey] = selectionValue;
        target.Requirements.RequiresAsync = true;
        target.Requirements.InlinedDialogFields.Add(dialogField);

        rewritten = Merge($"{opener}\n{{\n    return;\n}}", parts) with { RequiresAsync = true };
        return true;
    }

    /// <summary>A <c>return;</c> with nothing else in the branch, braced or not.</summary>
    private static bool IsBareReturn(StatementSyntax branch) => branch switch
    {
        ReturnStatementSyntax { Expression: null } => true,
        BlockSyntax { Statements: [ReturnStatementSyntax { Expression: null }] } => true,
        _ => false,
    };

    private static bool TryRewriteFileDialogIf(
        IfStatementSyntax ifStatement, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (!target.AllowsWindowApis
            || ifStatement.Condition is not BinaryExpressionSyntax comparison
            || !TryMatchShowDialogOkComparison(comparison, SyntaxKind.EqualsExpression, out var call)
            || !target.TryResolveControlField(call.Expression, out var dialogField)
            || !target.TryResolveFileDialog(dialogField, out var kind))
        {
            return false;
        }

        var variableName = $"{dialogField}{kind.SelectionSuffix}";
        var selectionKey = $"{dialogField}.{kind.PathMemberName}";

        target.DialogSelections[selectionKey] = $"{variableName}.Path.LocalPath";
        try
        {
            if (!TryRewriteBranch(ifStatement.Statement, target, out var thenBranch))
            {
                return false;
            }

            // An `else` runs when the user cancelled; nothing about that needs the selection.
            var parts = new List<RewrittenStatement> { thenBranch };
            var pattern = string.Format(CultureInfo.InvariantCulture, kind.SelectionPattern, variableName);
            var text =
                $"if (await {target.StorageProviderExpression}.{kind.PickerMethodName}({target.FileDialogOptionsExpression(dialogField, kind)}) is {pattern})"
                + $"\n{{\n{Indent(thenBranch.Text)}\n}}";

            if (ifStatement.Else is { } elseClause)
            {
                target.DialogSelections.Remove(selectionKey);
                if (!TryRewriteBranch(elseClause.Statement, target, out var elseBranch))
                {
                    return false;
                }

                parts.Add(elseBranch);
                text += $"\nelse\n{{\n{Indent(elseBranch.Text)}\n}}";
            }

            target.Requirements.RequiresAsync = true;
            target.Requirements.RequiredUsings.Add("Avalonia.Platform.Storage");
            target.Requirements.InlinedDialogFields.Add(dialogField);

            rewritten = Merge(text, parts);
            return true;
        }
        finally
        {
            target.DialogSelections.Remove(selectionKey);
        }
    }

    /// <summary>
    /// The two WinForms dialogs Avalonia has nothing at all for, and the bundled window this
    /// converter ships in their place. Kept here rather than in a Mapping table because exactly
    /// one call shape consults it - the same reason <c>DataFormatNames</c> lives here.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, (string TemplateKey, string ResultMember)> VisualDialogs =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["ColorDialog"] = ("ColorDialogFallback", "Color"),
            ["FontDialog"] = ("FontDialogFallback", "Font"),
        };

    /// <summary>
    /// <c>colorDialog1.Color = Color.Red;</c> / <c>fontDialog1.Font = label1.Font;</c> - what
    /// WinForms uses to open a dialog on a starting value.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The statement emits nothing of its own: Avalonia's replacement takes the seed as an
    /// argument to the call that replaces <c>ShowDialog</c>, so it is recorded here and spent
    /// there. This is the one assignment in the translation that legitimately disappears, and it
    /// is why it may only absorb a value it can actually translate - absorbing one it cannot
    /// would drop it in silence, and the rewriter has no way to report that.
    /// </para>
    /// <para>
    /// Refusing costs more than the seed: the body translation is a prefix, so one
    /// un-translatable statement takes every statement after it - the dialog included - with it.
    /// </para>
    /// </remarks>
    private static bool TryAbsorbDialogSeed(
        AssignmentExpressionSyntax assignment, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (!assignment.OperatorToken.IsKind(SyntaxKind.EqualsToken)
            || assignment.Left is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: var member } left
            || !target.TryResolveControlField(left.Expression, out var dialogField)
            || !target.TryResolveComponentTypeName(dialogField, out var componentType)
            || !VisualDialogs.TryGetValue(componentType, out var dialog)
            || member != dialog.ResultMember
            || !TryTranslateDialogSeed(assignment.Right, dialog.ResultMember, target, out var seed))
        {
            return false;
        }

        target.DialogSeeds[dialogField] = seed;
        rewritten = new RewrittenStatement("");
        return true;
    }

    /// <summary>The seed value, in the type the bundled dialog's parameter takes.</summary>
    private static bool TryTranslateDialogSeed(
        ExpressionSyntax expression, string resultMember, IRewriteTarget target, out string seed)
    {
        seed = "";

        if (resultMember == "Color")
        {
            // The same evaluator the designer path uses, so `Color.Red`, `SystemColors.Control`
            // and `Color.FromArgb(...)` all resolve - and agree with the AXAML by construction.
            if (PropertyValueFormatters.AsBrush(ExpressionEvaluator.Evaluate(expression)) is not { } hex)
            {
                return false;
            }

            seed = $"Color.Parse(\"{hex}\")";
            return true;
        }

        // `fontDialog1.Font = someControl.Font;` - a WinForms Font is one value, and the bundled
        // FontChoice is the four Avalonia properties it becomes.
        if (expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Font" } fontRead
            && target.TryResolveControlField(fontRead.Expression, out var sourceField)
            && target.SupportsStyleProperty(sourceField, AvaloniaStyleProperties.Font))
        {
            seed = $"new FontChoice({sourceField}.FontFamily, {sourceField}.FontSize, "
                + $"{sourceField}.FontWeight, {sourceField}.FontStyle)";
            return true;
        }

        return false;
    }

    /// <summary>The seed argument for a dialog call, spent once so a later call cannot reuse it.</summary>
    private static string TakeSeedArgument(string dialogField, IRewriteTarget target) =>
        target.DialogSeeds.Remove(dialogField, out var seed) ? $", {seed}" : "";

    /// <summary>
    /// <c>if (colorDialog1.ShowDialog(this) == DialogResult.OK) { … colorDialog1.Color … }</c>,
    /// translated **inline** onto a bundled dialog - the same shape as the file dialogs, and for
    /// the same reason: the Avalonia replacement returns the choice instead of being an object you
    /// ask afterwards.
    /// </summary>
    /// <remarks>
    /// A plain <c>is { }</c> pattern rather than the file dialogs' list pattern, because these
    /// return one nullable value. The binding is scoped to exactly the branch that used to read
    /// the dialog's property, which is also the only place the translation can honour - a use
    /// after the branch has nothing to refer to.
    /// </remarks>
    private static bool TryRewriteVisualDialogIf(
        IfStatementSyntax ifStatement, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (!target.AllowsWindowApis
            || ifStatement.Condition is not BinaryExpressionSyntax comparison
            || !TryMatchShowDialogOkComparison(comparison, SyntaxKind.EqualsExpression, out var call)
            || !target.TryResolveControlField(call.Expression, out var dialogField)
            || !target.TryResolveComponentTypeName(dialogField, out var componentType)
            || !VisualDialogs.TryGetValue(componentType, out var dialog))
        {
            return false;
        }

        var variableName = $"{dialogField}{dialog.ResultMember}";
        var selectionKey = $"{dialogField}.{dialog.ResultMember}";

        target.DialogSelections[selectionKey] = variableName;
        try
        {
            if (!TryRewriteBranch(ifStatement.Statement, target, out var thenBranch))
            {
                return false;
            }

            var parts = new List<RewrittenStatement> { thenBranch };
            var text =
                $"if (await {dialog.TemplateKey}.ShowAsync(this{TakeSeedArgument(dialogField, target)}) is {{ }} {variableName})"
                + $"\n{{\n{Indent(thenBranch.Text)}\n}}";

            if (ifStatement.Else is { } elseClause)
            {
                // An `else` runs when the user cancelled; nothing about that needs the selection.
                target.DialogSelections.Remove(selectionKey);
                if (!TryRewriteBranch(elseClause.Statement, target, out var elseBranch))
                {
                    return false;
                }

                parts.Add(elseBranch);
                text += $"\nelse\n{{\n{Indent(elseBranch.Text)}\n}}";
            }

            target.Requirements.RequiresAsync = true;
            target.Requirements.InlinedDialogFields.Add(dialogField);

            rewritten = Merge(text, [.. parts, new RewrittenStatement("", RequiredFallbackKeys: [dialog.TemplateKey])]);
            return true;
        }
        finally
        {
            target.DialogSelections.Remove(selectionKey);
        }
    }
}
