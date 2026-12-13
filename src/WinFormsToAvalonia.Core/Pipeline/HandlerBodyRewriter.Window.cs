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
/// The Form's own properties, which a <c>Window</c> spells differently.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    /// <summary>
    /// A <c>Form</c> property with an exact <c>Window</c> counterpart, per
    /// <see cref="WindowPropertyCatalog"/> - written either on the form itself (<c>this.Text</c>,
    /// or the bare <c>Text</c> designer code usually uses) or on a local holding another
    /// converted Form's View (<c>dialog.Text = "About";</c>).
    /// </summary>
    private static bool TryRewriteWindowPropertyAssignment(
        AssignmentExpressionSyntax assignment, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (!assignment.OperatorToken.IsKind(SyntaxKind.EqualsToken)
            || !TryResolveWindowProperty(assignment.Left, target, out var receiverPrefix, out var property))
        {
            return false;
        }

        string value;
        if (property.EnumTypeName is { } enumTypeName)
        {
            // `FormWindowState.Maximized` -> `WindowState.Maximized`. Only the members both
            // frameworks spell the same way, and the receiver is not checked beyond being a name:
            // what identifies the value is the member, and an unlisted member refuses anyway.
            if (assignment.Right is not MemberAccessExpressionSyntax
                {
                    Expression: IdentifierNameSyntax,
                    Name.Identifier.ValueText: var enumMember,
                }
                || property.EnumMemberNames?.Contains(enumMember) != true)
            {
                return false;
            }

            value = $"{enumTypeName}.{enumMember}";
        }
        else if (!TryRewriteExpression(assignment.Right, target, out value))
        {
            return false;
        }

        rewritten = new RewrittenStatement($"{receiverPrefix}{property.AvaloniaPropertyName} = {value};");
        return true;
    }

    /// <summary>
    /// Reading a window property. Strings are null-guarded like every other string read here:
    /// WinForms' <c>Form.Text</c> never returns null, Avalonia's <c>Window.Title</c> is
    /// <c>string?</c>, and the generated project enables nullable.
    /// </summary>
    private static bool TryRewriteWindowPropertyRead(ExpressionSyntax expression, IRewriteTarget target, out string text)
    {
        text = "";

        if (!TryResolveWindowProperty(expression, target, out var receiverPrefix, out var property))
        {
            return false;
        }

        var access = $"{receiverPrefix}{property.AvaloniaPropertyName}";
        text = property.ClrTypeName == "string" ? $"({access} ?? string.Empty)" : access;
        return true;
    }

    /// <summary>
    /// Resolves the left-hand side of a window-property access, yielding the receiver text to
    /// prefix the Avalonia property with - empty for the View itself, <c>"dialog."</c> for a
    /// local that holds one.
    /// </summary>
    private static bool TryResolveWindowProperty(
        ExpressionSyntax expression, IRewriteTarget target, out string receiverPrefix, out WindowProperty property)
    {
        receiverPrefix = "";
        property = null!;

        // `dialog.Text` on a local holding another converted Form's View. That one is a Window
        // whatever this host is, so it needs no reachability check of its own.
        if (expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.ValueText: var localName },
                Name.Identifier.ValueText: var localMember,
            }
            && target.Locals.TryGet(localName, out var kind)
            && kind == LocalKind.FormView)
        {
            receiverPrefix = $"{localName}.";
            return WindowPropertyCatalog.TryGet(localMember, out property);
        }

        // `this.Text` or the bare `Text` - only where a Window is reachable. A converted
        // UserControl has no Title, and a ViewModel has no window at all.
        if (!target.AllowsWindowApis || !target.ReachesWindow)
        {
            return false;
        }

        var ownName = expression switch
        {
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name.Identifier.ValueText: var name } => name,

            // A bare name could just as well be a local the body declared, and that shadows the
            // form's own property exactly as it would in the original.
            IdentifierNameSyntax { Identifier.ValueText: var name } when !target.Locals.TryGet(name, out _) => name,

            _ => "",
        };

        if (ownName.Length == 0 || !WindowPropertyCatalog.TryGet(ownName, out property))
        {
            return false;
        }

        // Empty where the View is the Window, so the emitted text is the bare `Title` it has
        // always been; the walk up to the Window otherwise.
        receiverPrefix = target.WindowMemberPrefix;
        return true;
    }
}
