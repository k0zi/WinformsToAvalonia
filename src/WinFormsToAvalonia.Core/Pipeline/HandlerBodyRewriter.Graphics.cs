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
/// <c>Graphics</c> drawing calls in a paint handler, and the text layout, typeface, stroke and colour expressions they take.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    /// <summary>
    /// <c>e.Graphics.DrawEllipse(Pens.SteelBlue, 10, 10, 200, 120);</c> - the body of a WinForms
    /// <c>Paint</c> handler, onto Avalonia's <c>DrawingContext</c>.
    /// </summary>
    /// <remarks>
    /// Reachable only inside a handler whose args type is the bundled paint surface's, because
    /// that is the one place <c>e.Graphics</c> resolves to anything - see
    /// <c>EventArgsMemberCatalog</c>. Every argument still has to translate on its own: the pen or
    /// brush through the same colour pipeline the designer path uses, the coordinates through
    /// <see cref="TryRewriteExpression"/>. A call the catalog does not list, or an overload with a
    /// different arity, refuses - and the prefix rule then leaves the remainder to a human, which
    /// is what happens to <c>DrawString</c>.
    /// </remarks>
    private static bool TryRewriteGraphicsCall(
        ExpressionSyntax? receiver,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (receiver is null
            || StripSuppression(receiver) is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Graphics" } graphics
            || !target.TryResolveEventArgsMember(graphics.Expression, "Graphics", out var context)
            || !GraphicsMemberCatalog.TryGet(methodName, out var call)
            || invocation.ArgumentList.Arguments.Count != call.ArgumentCount
            || !TryRewriteStroke(invocation.ArgumentList.Arguments[0].Expression, call.Stroke, target, out var stroke))
        {
            return false;
        }

        var values = new List<object> { stroke };

        foreach (var argument in invocation.ArgumentList.Arguments.Skip(1))
        {
            if (!TryRewriteExpression(argument.Expression, target, out var text))
            {
                return false;
            }

            values.Add(text);
        }

        rewritten = new RewrittenStatement(
            $"{context}.{string.Format(CultureInfo.InvariantCulture, call.Format, [.. values])};",
            // Point/Rect live in Avalonia, the brushes and pens in Avalonia.Media.
            RequiredUsings: ["Avalonia", "Avalonia.Media"]);
        return true;
    }

    /// <summary>
    /// <c>e.Graphics.DrawString(text, font, brush, x, y);</c> - the one drawing call whose
    /// arguments are not in the catalog's shape, and the only one that needs a font.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Its own matcher rather than a <see cref="GraphicsMemberCatalog"/> row for two reasons: the
    /// brush is the third argument rather than the first, and a WinForms <c>Font</c> is one object
    /// where Avalonia wants two values - a <c>Typeface</c> and an em size.
    /// </para>
    /// <para>
    /// Arity cannot tell the overloads apart - <c>(x, y)</c> and <c>(point, format)</c> are both
    /// five arguments - so the dispatch is on the *shape* of the fourth: a point or rectangle
    /// construction, <c>e.ClipRectangle</c>, or otherwise the two-coordinate form.
    /// </para>
    /// <para>
    /// Emitted with <c>CultureInfo.CurrentCulture</c> and <c>FlowDirection.LeftToRight</c>, which
    /// is what WinForms' <c>DrawString</c> did without being asked - it had no parameter for
    /// either.
    /// </para>
    /// </remarks>
    private static bool TryRewriteDrawString(
        ExpressionSyntax? receiver,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out RewrittenStatement rewritten)
    {
        rewritten = default;

        // `e.Graphics!.DrawString(...)` - the null-forgiving operator asserts something about the
        // WinForms expression, and the translated one is a different expression whose nullability
        // this converter decides itself.
        if (methodName != "DrawString"
            || receiver is null
            || StripSuppression(receiver) is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Graphics" } graphics
            || !target.TryResolveEventArgsMember(graphics.Expression, "Graphics", out var context)
            || invocation.ArgumentList.Arguments.Count < 4)
        {
            return false;
        }

        var arguments = invocation.ArgumentList.Arguments;

        // Everything after the brush is the placement, and optionally a StringFormat.
        if (!TryRewriteExpression(arguments[0].Expression, target, out var text)
            || !TryResolveTypeface(arguments[1].Expression, target, out var typeface, out var emSize)
            || !TryRewriteStroke(arguments[2].Expression, GraphicsStrokeKind.Brush, target, out var brush)
            || !TryResolveTextLayout([.. arguments.Skip(3)], target, out var origin, out var bounded, out var format)
            || !TryResolveStringFormat(format, bounded, out var settings))
        {
            return false;
        }

        var initializer = settings.Count == 0
            ? ""
            : "\n    {\n" + string.Join("", settings.Select(setting => $"        {setting},\n")) + "    }";

        rewritten = new RewrittenStatement(
            $"{context}.DrawText(" + "\n"
            + "    new FormattedText(" + "\n"
            + $"        {text}, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, {typeface}, {emSize}, {brush})"
            + initializer + "," + "\n"
            + $"    new Point({origin}));",
            RequiredUsings: ["System.Globalization", "Avalonia", "Avalonia.Media"]);
        return true;
    }

    /// <summary>
    /// Where the text goes: the arguments after the brush, as an origin plus - when WinForms gave
    /// a layout rectangle - the box to lay it out in.
    /// </summary>
    /// <remarks>
    /// <para>
    /// WinForms has three placements and Avalonia's <c>DrawText</c> has one, an origin. A point is
    /// that origin directly. A rectangle is the origin plus a size, and the size is not decoration:
    /// it is what made the text wrap, and it becomes <c>MaxTextWidth</c>/<c>MaxTextHeight</c> on
    /// the FormattedText, which is the same instruction.
    /// </para>
    /// <para>
    /// A point or rectangle has to be *constructed* in the call, or be <c>e.ClipRectangle</c>: a
    /// local of type <c>PointF</c> could not survive the conversion at all, since
    /// <c>System.Drawing</c> is not there to declare it.
    /// </para>
    /// </remarks>
    private static bool TryResolveTextLayout(
        IReadOnlyList<ArgumentSyntax> arguments,
        IRewriteTarget target,
        out string origin,
        out (string Width, string Height)? bounded,
        out ExpressionSyntax? format)
    {
        origin = "";
        bounded = null;
        format = null;

        if (arguments.Count is 0 or > 3)
        {
            return false;
        }

        var first = arguments[0].Expression;

        // `new RectangleF(x, y, w, h)` / `new Rectangle(...)`, or the surface's own clip.
        if (TryResolveLayoutRectangle(first, target, out var rectangleOrigin, out var size))
        {
            origin = rectangleOrigin;
            bounded = size;
            format = arguments.Count > 1 ? arguments[1].Expression : null;
            return arguments.Count <= 2;
        }

        // `new PointF(x, y)` / `new Point(x, y)`.
        if (first is ObjectCreationExpressionSyntax { ArgumentList.Arguments: [{ } px, { } py] } point
            && RoslynTypeNameHelper.GetSimpleTypeName(point.Type) is "PointF" or "Point"
            && TryRewriteExpression(px.Expression, target, out var pointX)
            && TryRewriteExpression(py.Expression, target, out var pointY))
        {
            origin = $"{pointX}, {pointY}";
            format = arguments.Count > 1 ? arguments[1].Expression : null;
            return arguments.Count <= 2;
        }

        // Otherwise the two-coordinate form, which needs both of them.
        if (arguments.Count < 2
            || !TryRewriteExpression(first, target, out var x)
            || !TryRewriteExpression(arguments[1].Expression, target, out var y))
        {
            return false;
        }

        origin = $"{x}, {y}";
        format = arguments.Count > 2 ? arguments[2].Expression : null;
        return true;
    }

    /// <summary>A WinForms layout rectangle, as an Avalonia origin and size.</summary>
    private static bool TryResolveLayoutRectangle(
        ExpressionSyntax expression,
        IRewriteTarget target,
        out string origin,
        out (string Width, string Height) size)
    {
        origin = "";
        size = default;

        // `e.ClipRectangle` / `e.MarginBounds` / `e.PageBounds` - already Avalonia Rects on the
        // bundled surfaces' args, so their members are read straight off them rather than
        // reconstructed. Named individually because being a Rect is what makes this safe, and
        // nothing else in the args catalog says so.
        if (expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var rectMember } clip
            && rectMember is "ClipRectangle" or "MarginBounds" or "PageBounds"
            && target.TryResolveEventArgsMember(clip.Expression, rectMember, out var rect))
        {
            origin = $"{rect}.X, {rect}.Y";
            size = ($"{rect}.Width", $"{rect}.Height");
            return true;
        }

        if (expression is not ObjectCreationExpressionSyntax
                { ArgumentList.Arguments: [{ } rx, { } ry, { } rw, { } rh] } rectangle
            || RoslynTypeNameHelper.GetSimpleTypeName(rectangle.Type) is not ("RectangleF" or "Rectangle")
            || !TryRewriteExpression(rx.Expression, target, out var x)
            || !TryRewriteExpression(ry.Expression, target, out var y)
            || !TryRewriteExpression(rw.Expression, target, out var width)
            || !TryRewriteExpression(rh.Expression, target, out var height))
        {
            return false;
        }

        origin = $"{x}, {y}";
        size = (width, height);
        return true;
    }

    /// <summary>
    /// The FormattedText initializer settings a call's layout - and its <c>StringFormat</c>, if it
    /// has one - add up to.
    /// </summary>
    /// <remarks>
    /// A StringFormat is only accepted alongside a layout rectangle, and that is the substance of
    /// the rule rather than a simplification: alignment and trimming both describe how text
    /// behaves *inside a box*, and Avalonia applies neither without a <c>MaxTextWidth</c>. On the
    /// point and two-coordinate overloads there is no box, so an alignment would be emitted and
    /// silently do nothing - see <see cref="TextFormatCatalog"/> for the rest.
    /// </remarks>
    private static bool TryResolveStringFormat(
        ExpressionSyntax? format,
        (string Width, string Height)? bounded,
        out List<string> settings)
    {
        settings = [];

        if (bounded is { } box)
        {
            settings.Add($"MaxTextWidth = {box.Width}");
            settings.Add($"MaxTextHeight = {box.Height}");
        }

        if (format is null)
        {
            return true;
        }

        if (bounded is null
            || format is not ObjectCreationExpressionSyntax
                { ArgumentList: null or { Arguments.Count: 0 } } created
            || RoslynTypeNameHelper.GetSimpleTypeName(created.Type) != "StringFormat")
        {
            return false;
        }

        foreach (var member in created.Initializer?.Expressions ?? default)
        {
            if (member is not AssignmentExpressionSyntax
                {
                    Left: IdentifierNameSyntax { Identifier.ValueText: var settingName },
                    Right: MemberAccessExpressionSyntax { Name.Identifier.ValueText: var valueName },
                })
            {
                return false;
            }

            switch (settingName)
            {
                case "Alignment" when TextFormatCatalog.TryGetAlignment(valueName, out var alignment):
                    settings.Add($"TextAlignment = TextAlignment.{alignment}");
                    break;

                case "Trimming" when TextFormatCatalog.TryGetTrimming(valueName, out var trimming):
                    settings.Add($"Trimming = TextTrimming.{trimming}");
                    break;

                default:
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A WinForms <c>Font</c> as the two values Avalonia wants: a <c>Typeface</c> and an em size.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three shapes, and nothing else. A <c>new Font(...)</c> literal goes through the same
    /// evaluator and formatters the designer path uses, so the point-to-pixel conversion is the
    /// one already written down rather than a second copy of it. A control's <c>Font</c> - or the
    /// Form's own - is read back off the four Avalonia properties this converter split it into
    /// everywhere else, and only where that element really carries them.
    /// </para>
    /// <para>
    /// <c>Underline</c> and <c>Strikeout</c> refuse. They are not slant or weight in Avalonia but
    /// a <c>TextDecorations</c> collection set on the FormattedText afterwards, and a Typeface
    /// cannot express them - so emitting one would silently drop the decoration.
    /// </para>
    /// </remarks>
    private static bool TryResolveTypeface(
        ExpressionSyntax expression, IRewriteTarget target, out string typeface, out string emSize)
    {
        typeface = "";
        emSize = "";

        // `new Font("Arial", 12f, FontStyle.Bold)`.
        if (expression is ObjectCreationExpressionSyntax
            && ExpressionEvaluator.Evaluate(expression) is PropertyValue.FontValue font)
        {
            if (PropertyValueFormatters.AsFontFamily(font) is not { } family
                || PropertyValueFormatters.AsFontSize(font) is not { } size
                || PropertyValueFormatters.AsTextDecorations(font) is not null)
            {
                return false;
            }

            var style = PropertyValueFormatters.AsFontStyle(font) is { } slant ? $"FontStyle.{slant}" : null;
            var weight = PropertyValueFormatters.AsFontWeight(font) is { } bold ? $"FontWeight.{bold}" : null;

            // The family is the designer's string *value*, so it is re-escaped as a literal.
            var familyLiteral = SymbolDisplay.FormatLiteral(family, quote: true);
            typeface = (style, weight) switch
            {
                (null, null) => $"new Typeface({familyLiteral})",
                ({ } s, null) => $"new Typeface({familyLiteral}, {s})",
                (null, { } w) => $"new Typeface({familyLiteral}, FontStyle.Normal, {w})",
                ({ } s, { } w) => $"new Typeface({familyLiteral}, {s}, {w})",
            };

            emSize = size;
            return true;
        }

        if (expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Font" } access
            && expression is not IdentifierNameSyntax { Identifier.ValueText: "Font" })
        {
            return false;
        }

        // `someControl.Font` - only where that element carries all four font properties.
        if (expression is MemberAccessExpressionSyntax owner
            && target.TryResolveControlField(owner.Expression, out var fieldName))
        {
            if (!target.SupportsStyleProperty(fieldName, AvaloniaStyleProperties.Font))
            {
                return false;
            }

            typeface = $"new Typeface({fieldName}.FontFamily, {fieldName}.FontStyle, {fieldName}.FontWeight)";
            emSize = $"{fieldName}.FontSize";
            return true;
        }

        // `this.Font` / the bare `Font` designer code usually writes - the View's own, which is a
        // Window or a UserControl and therefore a TemplatedControl, where all four live.
        if (!target.AllowsWindowApis
            || (expression is MemberAccessExpressionSyntax { Expression: not ThisExpressionSyntax }))
        {
            return false;
        }

        typeface = "new Typeface(FontFamily, FontStyle, FontWeight)";
        emSize = "FontSize";
        return true;
    }

    /// <summary>
    /// The pen or brush a drawing call leads with. WinForms has a <c>Pens</c> and a
    /// <c>Brushes</c> palette; Avalonia has neither, so both resolve to an explicit colour and a
    /// pen is built around the brush.
    /// </summary>
    private static bool TryRewriteStroke(
        ExpressionSyntax expression, GraphicsStrokeKind kind, IRewriteTarget target, out string text)
    {
        text = "";

        // A pen or brush local the body built - already the Avalonia object.
        if (TryRewriteDrawingToolLocal(expression, kind == GraphicsStrokeKind.Pen, target, out text))
        {
            return true;
        }

        if (!TryRewriteColorExpression(expression, target, out var brush))
        {
            return false;
        }

        text = kind == GraphicsStrokeKind.Pen ? $"new Pen({brush})" : brush;
        return true;
    }

    /// <summary>The two WinForms colour properties, and what each becomes.</summary>
    private static readonly IReadOnlyDictionary<string, (string AvaloniaName, AvaloniaStyleProperties Surface)> StyleColorProperties =
        new Dictionary<string, (string, AvaloniaStyleProperties)>(StringComparer.Ordinal)
        {
            ["BackColor"] = ("Background", AvaloniaStyleProperties.Background),
            ["ForeColor"] = ("Foreground", AvaloniaStyleProperties.Foreground),
        };

    /// <summary>A colour-valued expression, as an Avalonia brush.</summary>
    private static bool TryRewriteColorExpression(ExpressionSyntax expression, IRewriteTarget target, out string brush)
    {
        brush = "";

        // `colorDialog1.Color` inside an inlined colour-picker branch: the pattern variable is
        // already an Avalonia Color, so it only needs wrapping.
        if (expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Color" } picked
            && target.TryResolveControlField(picked.Expression, out var pickerField)
            && target.DialogSelections.TryGetValue($"{pickerField}.Color", out var chosen))
        {
            brush = $"new SolidColorBrush({chosen})";
            return true;
        }

        // `Color.Red`, `SystemColors.Control`, `Color.FromArgb(...)` - resolved by the same
        // evaluator the designer path uses, so the two agree by construction.
        if (PropertyValueFormatters.AsBrush(ExpressionEvaluator.Evaluate(expression)) is { } hex)
        {
            brush = $"new SolidColorBrush(Color.Parse(\"{hex}\"))";
            return true;
        }

        switch (StripSuppression(expression))
        {
            // `open ? Color.Black : label.BackColor` - a choice between two colours is a choice
            // between the two brushes.
            case ConditionalExpressionSyntax conditional:
                if (!TryRewriteExpression(conditional.Condition, target, out var condition)
                    || !TryRewriteColorExpression(conditional.WhenTrue, target, out var whenTrue)
                    || !TryRewriteColorExpression(conditional.WhenFalse, target, out var whenFalse))
                {
                    return false;
                }

                // Typed as the interface, so two different brush classes still have a common type.
                brush = $"({condition} ? (IBrush?){whenTrue} : {whenFalse})";
                return true;

            // `label.BackColor`: WinForms answers the ambient colour - the label's own, else its
            // parent's - and an unset Avalonia Background answers null, so the walk is a helper.
            case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "BackColor" } back
                when target.TryResolveControlCandidates(back.Expression, out var owner, out _):
                target.Requirements.RequiredFallbackKeys.Add("AmbientBackColorFallback");
                brush = $"AmbientBackColorFallback.Of({owner})";
                return true;

            // `label.ForeColor`: Foreground *is* inherited in Avalonia, so reading it already
            // answers what WinForms' ambient ForeColor does.
            case MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ForeColor" } fore
                when target.TryResolveControlCandidates(fore.Expression, out var owner, out _)
                    && target.SupportsStyleProperty(owner, AvaloniaStyleProperties.Foreground):
                brush = $"{owner}.Foreground";
                return true;

            default:
                return false;
        }
    }
}
