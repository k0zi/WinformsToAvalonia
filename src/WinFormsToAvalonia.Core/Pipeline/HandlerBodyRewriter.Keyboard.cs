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
/// Key and key-character tests in keyboard handlers.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    /// <summary>
    /// <c>e.KeyCode == Keys.Enter</c>, <c>e.KeyData == (Keys.Control | Keys.S)</c> and
    /// <c>e.Modifiers == Keys.Control</c>, with <c>!=</c> as their negation.
    /// </summary>
    /// <remarks>
    /// WinForms' <c>Keys</c> is one enum for keys and modifiers alike, and Avalonia splits it in two
    /// (<c>Key</c> and <c>KeyModifiers</c>) and spells some keys differently (<c>Next</c> is
    /// <c>PageDown</c>). So <c>e.KeyCode</c> on its own has no translation - <c>.ToString()</c> on
    /// it would give different text - but compared with a constant it does: the constant is
    /// translated through the same key table the menu shortcuts use
    /// (<see cref="PropertyValueFormatters.GestureKeys"/>), and a key outside it refuses.
    /// <c>KeyData</c> is the key <em>and</em> the exact modifier set, so it compares both.
    /// </remarks>
    private static bool TryRewriteKeyComparison(BinaryExpressionSyntax comparison, IRewriteTarget target, out string text)
    {
        text = "";
        if (!comparison.IsKind(SyntaxKind.EqualsExpression) && !comparison.IsKind(SyntaxKind.NotEqualsExpression))
        {
            return false;
        }

        // Either operand order.
        foreach (var (argsSide, constantSide) in new[] { (comparison.Left, comparison.Right), (comparison.Right, comparison.Left) })
        {
            if (StripParentheses(argsSide) is not MemberAccessExpressionSyntax
                {
                    Name.Identifier.ValueText: var member and ("KeyCode" or "KeyData" or "Modifiers"),
                    Expression: var receiver,
                }
                || !target.TryResolveEventArgsParameter(receiver, "KeyEventArgs", out var parameter)
                || !TryReadKeysConstant(constantSide, out var members))
            {
                continue;
            }

            var modifiers = members.Where(KeyModifierNames.ContainsKey).Select(m => KeyModifierNames[m]).ToList();
            var keys = members.Where(m => !KeyModifierNames.ContainsKey(m)).ToList();
            var modifierValue = modifiers.Count == 0
                ? "KeyModifiers.None"
                : string.Join(" | ", modifiers.Select(m => $"KeyModifiers.{m}"));

            string? test = member switch
            {
                "KeyCode" when modifiers.Count == 0 && keys is [var key] && PropertyValueFormatters.GestureKeys.TryGetValue(key, out var avaloniaKey)
                    => $"{parameter}.Key == Key.{avaloniaKey}",
                "KeyData" when keys is [var key] && PropertyValueFormatters.GestureKeys.TryGetValue(key, out var avaloniaKey)
                    => $"({parameter}.Key == Key.{avaloniaKey} && {parameter}.KeyModifiers == {(modifiers.Count > 1 ? $"({modifierValue})" : modifierValue)})",
                "Modifiers" when keys.Count == 0
                    => $"{parameter}.KeyModifiers == {(modifiers.Count > 1 ? $"({modifierValue})" : modifierValue)}",
                _ => null,
            };

            if (test is null)
            {
                return false;
            }

            text = comparison.IsKind(SyntaxKind.EqualsExpression) ? test : $"!({test})";
            return true;
        }

        return false;
    }

    /// <summary>The <c>char</c> classification methods a KeyPress filter calls on <c>e.KeyChar</c>.</summary>
    private static readonly HashSet<string> CharClassifiers = new(StringComparer.Ordinal)
    {
        "IsDigit", "IsLetter", "IsLetterOrDigit", "IsNumber", "IsWhiteSpace", "IsPunctuation",
        "IsSymbol", "IsUpper", "IsLower", "IsControl", "IsSeparator",
    };

    /// <summary>
    /// <c>char.IsDigit(e.KeyChar)</c> in a KeyPress handler - the line every WinForms character
    /// filter is built on - over Avalonia's <c>TextInputEventArgs.Text</c>.
    /// </summary>
    /// <remarks>
    /// A WinForms KeyPress carries one char; a TextInput carries a string, which for a keystroke is
    /// that same one character - so <c>All</c> is exact for typing, and for a multi-character input
    /// (an IME committing a word) it is the reading a filter means: every character must pass.
    /// <c>IsControl</c> translates too, and is always false here, because Avalonia raises no
    /// TextInput for Backspace or Enter - which is exactly what the common
    /// <c>!char.IsControl(c) &amp;&amp; !char.IsDigit(c)</c> filter relies on WinForms to let through.
    /// </remarks>
    private static bool TryRewriteKeyCharTest(InvocationExpressionSyntax invocation, IRewriteTarget target, out string text)
    {
        text = "";
        if (invocation.Expression is not MemberAccessExpressionSyntax
            {
                Expression: var owner,
                Name.Identifier.ValueText: var method,
            }
            || owner.ToString() is not ("char" or "Char" or "System.Char")
            || !CharClassifiers.Contains(method)
            || invocation.ArgumentList.Arguments is not [{ Expression: var argument }]
            || !TryResolveKeyChar(argument, target, out var parameter))
        {
            return false;
        }

        target.Requirements.RequiredUsings.Add("System.Linq");
        text = $"({parameter}.Text ?? string.Empty).All(char.{method})";
        return true;
    }

    /// <summary>
    /// <c>e.KeyChar == 'a'</c> as <c>e.Text == "a"</c> - for a printable character only.
    /// </summary>
    /// <remarks>
    /// A control character (<c>'\r'</c>, <c>'\b'</c>, <c>(char)Keys.Enter</c>) refuses rather than
    /// translates: WinForms raises KeyPress for Enter and Backspace, and Avalonia raises no TextInput
    /// for them at all, so the translated comparison would compile and never be true. Those handlers
    /// belong on KeyDown, which is the advice the checklist gives when the body stops here.
    /// </remarks>
    private static bool TryRewriteKeyCharComparison(BinaryExpressionSyntax comparison, IRewriteTarget target, out string text)
    {
        text = "";
        if (!comparison.IsKind(SyntaxKind.EqualsExpression) && !comparison.IsKind(SyntaxKind.NotEqualsExpression))
        {
            return false;
        }

        foreach (var (argsSide, constantSide) in new[] { (comparison.Left, comparison.Right), (comparison.Right, comparison.Left) })
        {
            if (!TryResolveKeyChar(argsSide, target, out var parameter)
                || StripParentheses(constantSide) is not LiteralExpressionSyntax { Token.Value: char literal }
                || char.IsControl(literal))
            {
                continue;
            }

            text = $"{parameter}.Text {comparison.OperatorToken} {SymbolDisplay.FormatLiteral(literal.ToString(), quote: true)}";
            return true;
        }

        return false;
    }

    /// <summary><c>e.KeyChar</c>, where <c>e</c> is this handler's TextInput args.</summary>
    private static bool TryResolveKeyChar(ExpressionSyntax expression, IRewriteTarget target, out string parameter)
    {
        parameter = "";
        return StripParentheses(expression) is MemberAccessExpressionSyntax
            {
                Name.Identifier.ValueText: "KeyChar",
                Expression: var receiver,
            }
            && target.TryResolveEventArgsParameter(receiver, "TextInputEventArgs", out parameter);
    }

    /// <summary>The <c>Keys</c> modifier members and their <c>KeyModifiers</c> spelling.</summary>
    private static readonly Dictionary<string, string> KeyModifierNames = new(StringComparer.Ordinal)
    {
        ["Control"] = "Control",
        ["Shift"] = "Shift",
        ["Alt"] = "Alt",
    };

    /// <summary>
    /// <c>Keys.X</c> or <c>Keys.A | Keys.B</c> (any qualification of <c>Keys</c>), as its member
    /// names - and nothing else: a non-constant operand anywhere refuses the whole value.
    /// </summary>
    private static bool TryReadKeysConstant(ExpressionSyntax expression, out List<string> members)
    {
        members = [];
        var pending = new Stack<ExpressionSyntax>();
        pending.Push(expression);
        while (pending.Count > 0)
        {
            switch (StripParentheses(pending.Pop()))
            {
                case BinaryExpressionSyntax union when union.IsKind(SyntaxKind.BitwiseOrExpression):
                    pending.Push(union.Right);
                    pending.Push(union.Left);
                    break;
                case MemberAccessExpressionSyntax { Expression: var owner, Name.Identifier.ValueText: var name }
                    when owner.ToString() is "Keys" or "System.Windows.Forms.Keys" or "global::System.Windows.Forms.Keys":
                    members.Add(name);
                    break;
                default:
                    return false;
            }
        }

        return members.Count > 0;
    }

    private static ExpressionSyntax StripParentheses(ExpressionSyntax expression) =>
        expression is ParenthesizedExpressionSyntax parenthesized ? StripParentheses(parenthesized.Expression) : expression;
}
