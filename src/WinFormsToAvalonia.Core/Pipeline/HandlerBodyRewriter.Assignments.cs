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
/// Assignments to control properties: plain, compound, style colours and fonts.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    private static bool TryRewriteAssignment(
        AssignmentExpressionSyntax assignment, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        // `colorDialog1.Color = Color.Red;` before the dialog is shown - absorbed rather than
        // emitted, and spent as an argument when the ShowAsync call is written.
        if (TryAbsorbDialogSeed(assignment, target, out rewritten))
        {
            return true;
        }

        // `Properties.Settings.Default.UserName = nameBox.Text;` - a user-scoped setting, on the
        // generated class. An application-scoped one has no setter there either, so it stops.
        if (ExpressionEvaluator.TryGetProjectSettingName(assignment.Left) is { } settingName)
        {
            if (!target.ProjectSettings.Writable.Contains(settingName)
                || !TryRewriteExpression(assignment.Right, target, out var settingValue))
            {
                return false;
            }

            rewritten = new RewrittenStatement(
                $"{target.ProjectSettings.InstanceExpression}.{settingName} {assignment.OperatorToken} {settingValue};");
            return true;
        }

        // `this.bindingSource1.DataSource = new BindingList<Row> { new Row { ... }, ... };` -
        // the rows themselves. Checked before the right-hand side is translated, because the
        // generic expression path has no case for object creation and would (correctly) refuse.
        if (TryRewriteBindingSourceDataSource(assignment, target, out rewritten))
        {
            return true;
        }

        // `label = new ToolStripStatusLabel();` into a runtime-control field, and a control's
        // `Location`/`Size`/`Left`/`Top` - see HandlerBodyRewriter.RuntimeControls.cs.
        if (TryRewriteRuntimeControlAssignment(assignment, target, out rewritten)
            || TryRewriteLayoutAssignment(assignment, target, out rewritten))
        {
            return true;
        }

        // `dataGridView1.DataSource = orders;` - a plain list of rows, the grid's ItemsSource.
        if (TryRewriteGridDataSource(assignment, target, out rewritten))
        {
            return true;
        }

        // `p.DashStyle = DashStyle.Dash;` on a pen the body built.
        if (TryRewriteDrawingToolAssignment(assignment, target, out rewritten))
        {
            return true;
        }

        // `this.Cursor = Cursors.WaitCursor;` - a stock cursor, which Avalonia constructs.
        if (TryRewriteCursorAssignment(assignment, target, out rewritten))
        {
            return true;
        }

        // `this.notesRichTextBox.Font = fontDialog1.Font;` - one WinForms value, four Avalonia
        // properties.
        if (TryRewriteFontAssignment(assignment, target, out rewritten))
        {
            return true;
        }

        // `this.plainPanel.BackColor = Color.Red;` - a colour, which Avalonia spells as a brush.
        // Checked before the right-hand side is translated, for the same reason the window
        // properties are: `Color.Red` is a System.Drawing name the generic expression path would
        // (correctly) refuse.
        if (TryRewriteStyleColorAssignment(assignment, target, out rewritten))
        {
            return true;
        }

        // `this.Text = "..."` / `dialog.WindowState = ...` - a Form property that is really a
        // Window property. Checked before the right-hand side is translated, because an enum
        // value like `FormWindowState.Maximized` is a WinForms name the generic expression path
        // would (correctly) refuse.
        if (TryRewriteWindowPropertyAssignment(assignment, target, out rewritten))
        {
            return true;
        }

        if (!TryRewriteExpression(assignment.Right, target, out var right))
        {
            return false;
        }

        // A local holds a plain .NET value, so any compound operator on it is ordinary .NET.
        // A control property is only assigned with `=`: a compound operator would read it too,
        // and the read path (which null-guards) cannot be spliced into the left of an assignment.
        if (assignment.Left is IdentifierNameSyntax { Identifier.ValueText: var localName }
            && target.Locals.TryGet(localName, out var localKind)
            && localKind == LocalKind.Value)
        {
            rewritten = new RewrittenStatement($"{localName} {assignment.OperatorToken} {right};");
            return true;
        }

        // `this.isBusy = busy;` / `isBusy = busy;` - a Form field this run carries over. Any
        // operator: it holds a plain .NET value, the same argument that allows one on a local.
        if (FormFieldNameOf(assignment.Left) is { } assignedField && target.IsPromotedField(assignedField))
        {
            rewritten = new RewrittenStatement($"{assignedField} {assignment.OperatorToken} {right};");
            return true;
        }

        // `label1.Text += x;` - a compound assignment to a control property is the read and the
        // write it abbreviates, and both halves translate on their own: the read through the
        // null-guarding path, the write through the plain one.
        if (TryRewriteCompoundControlAssignment(assignment, right, target, out rewritten))
        {
            return true;
        }

        if (!assignment.OperatorToken.IsKind(SyntaxKind.EqualsToken))
        {
            return false;
        }

        // `e.Cancel = true;` - settable only through a plain member path; a translation that
        // computes something (the pointer position) is a read, and cannot be assigned to.
        if (assignment.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var argsMemberName } argsAccess
            && target.TryResolveEventArgsMember(argsAccess.Expression, argsMemberName, out var argsTarget)
            && !argsTarget.Contains('(', StringComparison.Ordinal))
        {
            rewritten = new RewrittenStatement($"{argsTarget} = {right};");
            return true;
        }

        // `fileSystemWatcher1.Path = ...` / `process1.StartInfo.FileName = ...` - a property of
        // a component this run emits unchanged, so the path survives verbatim. Only `=`: a
        // compound operator on this shape could just as easily be an event subscription
        // (`worker.DoWork += Foo`), which is a different thing entirely.
        if (assignment.Left is MemberAccessExpressionSyntax componentLeftAccess
            && TryRewriteComponentPath(componentLeftAccess, target, out var componentLeft))
        {
            rewritten = new RewrittenStatement($"{componentLeft} = {right};");
            return true;
        }

        // `clockTimer.Enabled = false;` on a Timer this run emits as a DispatcherTimer field.
        // A whole statement rather than a left-hand side, because Interval changes type.
        if (assignment.Left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var timerMember } timerAccess
            && target.TryResolveControlField(timerAccess.Expression, out var timerField)
            && target.IsDispatcherTimerField(timerField)
            && DispatcherTimerMemberCatalog.TryGetWrite(timerField, timerMember, right, out var timerWrite))
        {
            rewritten = new RewrittenStatement(timerWrite, RequiredUsings: ["System"]);
            return true;
        }

        if (!TryResolveControlProperty(assignment.Left, target, forWrite: true, out var left))
        {
            return false;
        }

        // A property whose value has to be rewritten to cross - WinForms' WordWrap bool against
        // Avalonia's TextWrapping enum - is written through the catalog rather than assigned as
        // it stands. Only with `=`: a compound operator would read it too, and reading is the
        // other half of the same conversion, which cannot be spliced into a left-hand side.
        if (target.TryResolveWrittenProperty(assignment.Left, out var writtenProperty)
            && writtenProperty.ValueShape != BindableValueShape.Same)
        {
            if (!assignment.OperatorToken.IsKind(SyntaxKind.EqualsToken))
            {
                return false;
            }

            rewritten = new RewrittenStatement(
                $"{left} = {BindablePropertyCatalog.WriteExpression(right, writtenProperty)};",
                RequiredUsings: ["Avalonia.Media"]);
            return true;
        }

        rewritten = new RewrittenStatement($"{left} = {right};");
        return true;
    }

    /// <summary>
    /// <c>label1.Text += suffix;</c> as <c>label1.Text = (label1.Text ?? string.Empty) + suffix;</c>.
    /// </summary>
    /// <remarks>
    /// C# defines <c>a op= b</c> as <c>a = a op b</c> (with <c>a</c> evaluated once, which a
    /// control field's property path makes no difference to), so expanding it is exact. The read
    /// half is the same expression a plain read of the property produces - converted back to the
    /// WinForms type, so <c>+</c> still means what it meant (string concatenation on a
    /// <c>Text</c>, arithmetic on a <c>Value</c>). A property whose value has to be rewritten on
    /// the way in (<see cref="BindableValueShape"/>) goes through the same write conversion a plain
    /// assignment does.
    /// </remarks>
    private static bool TryRewriteCompoundControlAssignment(
        AssignmentExpressionSyntax assignment, string right, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        var binaryOperator = assignment.Kind() switch
        {
            SyntaxKind.AddAssignmentExpression => "+",
            SyntaxKind.SubtractAssignmentExpression => "-",
            SyntaxKind.MultiplyAssignmentExpression => "*",
            SyntaxKind.DivideAssignmentExpression => "/",
            SyntaxKind.ModuloAssignmentExpression => "%",
            SyntaxKind.AndAssignmentExpression => "&",
            SyntaxKind.OrAssignmentExpression => "|",
            SyntaxKind.ExclusiveOrAssignmentExpression => "^",
            _ => null,
        };

        if (binaryOperator is null
            || assignment.Left is not MemberAccessExpressionSyntax
            || !TryResolveControlProperty(assignment.Left, target, forWrite: false, out var current)
            || !TryResolveControlProperty(assignment.Left, target, forWrite: true, out var left))
        {
            return false;
        }

        var operand = IsSingleTerm(assignment.Right) ? right : $"({right})";
        var value = $"{current} {binaryOperator} {operand}";

        if (target.TryResolveWrittenProperty(assignment.Left, out var writtenProperty)
            && writtenProperty.ValueShape != BindableValueShape.Same)
        {
            rewritten = new RewrittenStatement(
                $"{left} = {BindablePropertyCatalog.WriteExpression($"({value})", writtenProperty)};",
                RequiredUsings: ["Avalonia.Media"]);
            return true;
        }

        rewritten = new RewrittenStatement($"{left} = {value};");
        return true;
    }

    /// <summary>
    /// <c>control.BackColor = &lt;colour&gt;</c> / <c>ForeColor</c>, which Avalonia spells as a
    /// <c>Background</c>/<c>Foreground</c> <em>brush</em>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The colour itself goes through <see cref="ExpressionEvaluator"/> and
    /// <see cref="PropertyValueFormatters.AsBrush"/> - the very same pair the designer path uses -
    /// so a colour written in a handler and the same colour written in the designer can never come
    /// out differently. Anything those two cannot resolve to a literal (a computed colour, another
    /// control's <c>BackColor</c>) is refused rather than guessed at, exactly as in the AXAML.
    /// </para>
    /// <para>
    /// Gated on the *element*, through the same table <c>AxamlEmitter</c> consults: a Panel has a
    /// Background but no Foreground, an Image has neither, and writing one that is not there is a
    /// compile error in the generated project.
    /// </para>
    /// </remarks>
    private static bool TryRewriteStyleColorAssignment(
        AssignmentExpressionSyntax assignment, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (!assignment.OperatorToken.IsKind(SyntaxKind.EqualsToken)
            || assignment.Left is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: var winFormsName } access
            || !StyleColorProperties.TryGetValue(winFormsName, out var style)
            || !target.TryResolveControlField(access.Expression, out var fieldName)
            || !target.SupportsStyleProperty(fieldName, style.Surface))
        {
            return false;
        }

        if (!TryRewriteColorExpression(assignment.Right, target, out var brush))
        {
            return false;
        }

        rewritten = new RewrittenStatement(
            $"{fieldName}.{style.AvaloniaName} = {brush};",
            RequiredUsings: ["Avalonia.Media"]);
        return true;
    }

    /// <summary>
    /// <c>control.Font = fontDialog1.Font</c> - the one font assignment this converter takes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One statement becomes four, which is a change of shape rather than of spelling: WinForms'
    /// <c>Font</c> is a single object where Avalonia has <c>FontFamily</c>, <c>FontSize</c>,
    /// <c>FontWeight</c> and <c>FontStyle</c>. Faithful because all four are written together, so
    /// nothing can observe a half-applied font.
    /// </para>
    /// <para>
    /// Only from a font-dialog result, and that restriction is what makes it provable: the value
    /// comes from <c>FontDialogFallback</c>, a record this repo ships, so its four members are a
    /// known fact rather than something inferred about an arbitrary WinForms <c>Font</c>
    /// expression - which would need the family and size resolved to literals first.
    /// </para>
    /// </remarks>
    private static bool TryRewriteFontAssignment(
        AssignmentExpressionSyntax assignment, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (!assignment.OperatorToken.IsKind(SyntaxKind.EqualsToken)
            || assignment.Left is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Font" } access
            || !target.TryResolveControlField(access.Expression, out var fieldName)
            || !target.SupportsStyleProperty(fieldName, AvaloniaStyleProperties.Font)
            || assignment.Right is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Font" } picked
            || !target.TryResolveControlField(picked.Expression, out var dialogField)
            || !target.DialogSelections.TryGetValue($"{dialogField}.Font", out var chosen))
        {
            return false;
        }

        rewritten = new RewrittenStatement(
            $"{fieldName}.FontFamily = {chosen}.Family;\n"
            + $"{fieldName}.FontSize = {chosen}.Size;\n"
            + $"{fieldName}.FontWeight = {chosen}.Weight;\n"
            + $"{fieldName}.FontStyle = {chosen}.Style;",
            RequiredUsings: ["Avalonia.Media"]);
        return true;
    }
}
