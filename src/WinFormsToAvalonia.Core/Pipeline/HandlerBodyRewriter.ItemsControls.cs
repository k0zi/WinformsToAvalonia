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
/// Items controls: list and combo items, TreeView nodes, ListView rows, CheckedListBox ticks and the selected tab header.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    /// <summary>
    /// <c>treeView.Nodes.Add("x")</c> and <c>Nodes.Clear()</c>, on the control or on a node.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Avalonia's <c>ItemsControl.Items</c> is a real, mutable collection, and a
    /// <c>TreeViewItem.Header</c> is an <c>object</c> - so a WinForms tree built at run time has
    /// an exact counterpart, which is worth saying because this converter refused it for a long
    /// time as "an application design decision". Populating an <c>ObservableCollection</c> and
    /// binding <c>ItemsSource</c> is the better *end state*; it is not what the original said.
    /// </para>
    /// <para>
    /// Only a string header. <c>Nodes.Add(new TreeNode(...))</c> carries an image index, a tag and
    /// child nodes of its own, none of which has a counterpart on a bare TreeViewItem.
    /// </para>
    /// </remarks>
    private static bool TryRewriteTreeNodeCall(
        ExpressionSyntax? receiver,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (receiver is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Nodes" } nodes
            || !TryResolveTreeReceiver(nodes.Expression, target, out var owner))
        {
            return false;
        }

        if (methodName == "Clear" && invocation.ArgumentList.Arguments.Count == 0)
        {
            rewritten = new RewrittenStatement($"{owner}.Items.Clear();");
            return true;
        }

        if (methodName == "Add"
            && invocation.ArgumentList.Arguments is [{ Expression: { } header }]
            && TryRewriteExpression(header, target, out var headerText))
        {
            rewritten = new RewrittenStatement($"{owner}.Items.Add(new TreeViewItem {{ Header = {headerText} }});");
            return true;
        }

        return false;
    }

    /// <summary>
    /// <c>treeView1.ExpandAll()</c>, as the loop Avalonia needs for it.
    /// </summary>
    /// <remarks>
    /// Avalonia has no single call, which is why this was written off as having no counterpart -
    /// but <c>ExpandSubTree</c> expands the item <em>and every descendant</em>, so running it over
    /// the root items expands the whole tree. That is what ExpandAll means, and it is the reason
    /// "no one-call equivalent" and "no equivalent" are not the same answer.
    /// </remarks>
    private static bool TryRewriteExpandAll(
        ExpressionSyntax? receiver,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (methodName != "ExpandAll"
            || invocation.ArgumentList.Arguments.Count != 0
            || receiver is null
            || !target.TryResolveControlField(receiver, out var fieldName)
            || !target.TryResolveControlTypeName(fieldName, out var typeName)
            || typeName != "TreeView")
        {
            return false;
        }

        // OfType rather than a cast: this conversion only ever puts TreeViewItems in there, and
        // anything a human adds later is skipped rather than throwing.
        rewritten = new RewrittenStatement(
            $"foreach (var w2aNode in {fieldName}.Items.OfType<TreeViewItem>())\n"
            + "{\n"
            + $"    {fieldName}.ExpandSubTree(w2aNode);\n"
            + "}",
            RequiredUsings: ["System.Linq"]);
        return true;
    }

    /// <summary>
    /// <c>comboBox1.Items[i]</c>, read - on a list whose items are the objects code put there.
    /// </summary>
    /// <remarks>
    /// Where the AXAML declares item elements, those come back as <c>ComboBoxItem</c>s rather than
    /// the strings WinForms held, so it is refused there. Avalonia types the indexer
    /// <c>object?</c>; the cast the original wrote (<c>(string)...</c>) is then a nullable
    /// conversion WinForms code never annotated, which is why the file disables those warnings.
    /// </remarks>
    private static bool TryRewriteListItemRead(ElementAccessExpressionSyntax access, IRewriteTarget target, out string text)
    {
        text = "";

        if (access is not { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Items" } items, ArgumentList.Arguments: [{ NameColon: null } index] }
            || !index.RefKindKeyword.IsKind(SyntaxKind.None)
            || !target.TryResolveControlField(items.Expression, out var fieldName)
            || !target.TryResolveListItems(fieldName, out var hasDesignerItems)
            || hasDesignerItems
            || !TryRewriteExpression(index.Expression, target, out var indexText))
        {
            return false;
        }

        target.Requirements.UsedPassThrough = true;
        text = $"{fieldName}.Items[{indexText}]";
        return true;
    }

    /// <summary>An operand that a prefix cast cannot split: a name, a member, a call, an index, a literal, parentheses.</summary>
    private static bool IsSingleTerm(ExpressionSyntax expression) =>
        expression is IdentifierNameSyntax or MemberAccessExpressionSyntax or InvocationExpressionSyntax
            or ElementAccessExpressionSyntax or LiteralExpressionSyntax or ParenthesizedExpressionSyntax
            or ThisExpressionSyntax;

    /// <summary>
    /// <c>comboBox1.Items.Clear()</c>, <c>.Add(x)</c>, <c>.AddRange(array)</c>, <c>.Insert(i, x)</c>,
    /// <c>.Remove(x)</c>, <c>.RemoveAt(i)</c> - on a ComboBox or ListBox that kept its own items.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Avalonia's <c>ItemsControl.Items</c> is a plain list of objects, as WinForms' was, so these
    /// are the same calls - except <c>AddRange</c>, which it does not have, and which becomes the
    /// loop it always stood for. The items are whatever the original added (usually strings); an
    /// <c>ItemsControl</c> shows a non-control item by its <c>ToString()</c>, which is also what
    /// WinForms showed without a <c>DisplayMember</c>.
    /// </para>
    /// <para>
    /// <c>Remove(x)</c> finds an item by value, so it is refused where the AXAML declares item
    /// elements - those are <c>ComboBoxItem</c>s now, and <c>Remove("A")</c> would quietly find
    /// nothing. A bound list (<c>ItemsSource</c>) refuses everything: Avalonia throws on a write
    /// to <c>Items</c> while one is set.
    /// </para>
    /// </remarks>
    private static bool TryRewriteListItemsCall(
        ExpressionSyntax? receiver,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (receiver is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Items" } items
            || !target.TryResolveControlField(items.Expression, out var fieldName)
            || !target.TryResolveListItems(fieldName, out var hasDesignerItems)
            || !TryRewriteArguments(invocation, target, out var arguments))
        {
            return false;
        }

        var statement = (methodName, arguments.Count) switch
        {
            ("Clear", 0) => $"{fieldName}.Items.Clear();",
            ("Add", 1) => $"{fieldName}.Items.Add({arguments[0]});",
            ("Insert", 2) => $"{fieldName}.Items.Insert({arguments[0]}, {arguments[1]});",
            ("RemoveAt", 1) => $"{fieldName}.Items.RemoveAt({arguments[0]});",
            ("Remove", 1) when !hasDesignerItems => $"{fieldName}.Items.Remove({arguments[0]});",
            ("AddRange", 1) => $"foreach (var w2aItem in {arguments[0]})\n{{\n    {fieldName}.Items.Add(w2aItem);\n}}",
            _ => null,
        };

        if (statement is null)
        {
            return false;
        }

        rewritten = new RewrittenStatement(statement);
        return true;
    }

    /// <summary>
    /// <c>listView1.Items.Add(new ListViewItem("x"))</c> and <c>Items.Clear()</c>, on a ListView
    /// that became a <c>ListBox</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both halves of the ListView mapping, which are genuinely different programs. On a
    /// <c>ListBox</c> the item is the control's own, so <c>Items</c> is mutated directly. In
    /// <c>View.Details</c> a ListView becomes a <c>DataGrid</c>, whose rows are data objects
    /// bound through columns - so the row goes into the ViewModel collection
    /// <see cref="ListViewRowsPlan"/> created, as the <c>string[]</c> of sub-item texts a
    /// <c>ListViewItem</c> already is. No type is invented: column <i>i</i> binds to <c>[i]</c>.
    /// </para>
    /// <para>
    /// The array length must equal the designer's column count. A mismatch is refused rather than
    /// padded or truncated - and a Details ListView with no columns at all gets no plan, so it is
    /// refused too, because there is no row shape to translate into.
    /// </para>
    /// </remarks>
    private static bool TryRewriteListViewItemCall(
        ExpressionSyntax? receiver,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (receiver is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Items" } items
            || !target.TryResolveControlField(items.Expression, out var fieldName)
            || !target.TryResolveControlTypeName(fieldName, out var typeName)
            || typeName != "ListView"
            || !target.TryResolveMappedElementName(fieldName, out var elementName))
        {
            return false;
        }

        if (elementName == "DataGrid")
        {
            return TryRewriteListViewRowCall(fieldName, methodName, invocation, target, out rewritten);
        }

        if (elementName != "ListBox")
        {
            return false;
        }

        if (methodName == "Clear" && invocation.ArgumentList.Arguments.Count == 0)
        {
            rewritten = new RewrittenStatement($"{fieldName}.Items.Clear();");
            return true;
        }

        // `new ListViewItem("text")` only - the one-argument, one-column form.
        if (methodName == "Add"
            && invocation.ArgumentList.Arguments is
                [{ Expression: ObjectCreationExpressionSyntax { ArgumentList.Arguments: [{ Expression: { } content }] } creation }]
            && RoslynTypeNameHelper.GetSimpleTypeName(creation.Type) == "ListViewItem"
            && TryRewriteExpression(content, target, out var contentText))
        {
            rewritten = new RewrittenStatement($"{fieldName}.Items.Add(new ListBoxItem {{ Content = {contentText} }});");
            return true;
        }

        return false;
    }

    /// <summary>
    /// <c>checkedListBox1.SetItemChecked(0, true)</c> and <c>GetItemChecked(0)</c> - the per-item
    /// tick, onto the row object that now carries it.
    /// </summary>
    /// <remarks>
    /// One shape, both directions, and both are exact: the WinForms call named an index and a
    /// bool, and so does the translation. <c>CheckedItems</c>/<c>CheckedIndices</c> deliberately
    /// do not go through here - they are WinForms collection types, and handing back a LINQ query
    /// that merely looks like one would let <c>.Add</c> or <c>.Count</c> compile against something
    /// that is not the same object.
    /// </remarks>
    private static bool TryRewriteCheckedListItem(
        ExpressionSyntax? receiver,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out string text)
    {
        text = "";

        if (methodName is not ("SetItemChecked" or "GetItemChecked")
            || receiver is null
            || !target.TryResolveControlField(receiver, out var fieldName)
            || !target.TryResolveCheckedList(fieldName, out var plan))
        {
            return false;
        }

        var arguments = invocation.ArgumentList.Arguments;
        var expected = methodName == "SetItemChecked" ? 2 : 1;

        if (arguments.Count != expected
            || !TryRewriteExpression(arguments[0].Expression, target, out var index))
        {
            return false;
        }

        var row = $"{ViewModelFieldName}.{plan.ViewModelPropertyName}[{index}].IsChecked";

        if (methodName == "GetItemChecked")
        {
            text = row;
            return true;
        }

        if (!TryRewriteExpression(arguments[1].Expression, target, out var value))
        {
            return false;
        }

        text = $"{row} = {value}";
        return true;
    }

    /// <summary>
    /// The DataGrid half: rows go into the ViewModel collection, one <c>string[]</c> per row.
    /// </summary>
    private static bool TryRewriteListViewRowCall(
        string fieldName,
        string methodName,
        InvocationExpressionSyntax invocation,
        IRewriteTarget target,
        out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (!target.TryResolveListViewRows(fieldName, out var plan))
        {
            return false;
        }

        var receiver = $"{ViewModelFieldName}.{plan.ViewModelPropertyName}";

        if (methodName == "Clear" && invocation.ArgumentList.Arguments.Count == 0)
        {
            rewritten = new RewrittenStatement($"{receiver}.Clear();");
            return true;
        }

        if (methodName != "Add"
            || invocation.ArgumentList.Arguments is not [{ Expression: ObjectCreationExpressionSyntax creation }]
            || RoslynTypeNameHelper.GetSimpleTypeName(creation.Type) != "ListViewItem"
            || creation.Initializer is not null
            || creation.ArgumentList?.Arguments is not [{ Expression: { } argument }])
        {
            return false;
        }

        // `new ListViewItem(new[] { "a", "b" })` - the sub-item texts, in column order. The
        // one-string form is the same thing on a one-column grid, and the count check below is
        // what makes it nothing at all on a wider one.
        List<ExpressionSyntax> cells = argument switch
        {
            ImplicitArrayCreationExpressionSyntax { Initializer: { } values } => [.. values.Expressions],
            ArrayCreationExpressionSyntax { Initializer: { } values } => [.. values.Expressions],
            _ => [argument],
        };

        if (cells.Count != plan.ColumnFieldNames.Count)
        {
            return false;
        }

        var texts = new List<string>();
        foreach (var cell in cells)
        {
            if (!TryRewriteExpression(cell, target, out var cellText))
            {
                return false;
            }

            texts.Add(cellText);
        }

        rewritten = new RewrittenStatement($"{receiver}.Add(new[] {{ {string.Join(", ", texts)} }});");
        return true;
    }

    /// <summary>
    /// What a <c>.Nodes</c> hangs off: a TreeView this View has a field for, or a local holding a
    /// node that an earlier <c>Nodes.Add</c> returned.
    /// </summary>
    private static bool TryResolveTreeReceiver(ExpressionSyntax expression, IRewriteTarget target, out string text)
    {
        text = "";

        if (expression is IdentifierNameSyntax { Identifier.ValueText: var localName }
            && target.Locals.TryGet(localName, out var kind)
            && kind == LocalKind.TreeNode)
        {
            text = localName;
            return true;
        }

        if (target.TryResolveControlField(expression, out var fieldName)
            && target.TryResolveControlTypeName(fieldName, out var typeName)
            && typeName == "TreeView")
        {
            text = fieldName;
            return true;
        }

        return false;
    }

    /// <summary>
    /// <c>tabControl1.SelectedTab?.Text</c> - the one thing WinForms code usually asks a
    /// TabControl.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Provable because the <c>TabPage</c> → <c>TabItem</c> mapping is this converter's own: if
    /// the <c>SelectedItem</c> is not null it <em>is</em> a TabItem, because this conversion made
    /// every page one. The header is an <c>object</c>, so it is read back as a string the same way
    /// a Button's <c>Content</c> is.
    /// </para>
    /// <para>
    /// Only the <c>?.</c> form. WinForms' <c>SelectedTab</c> is non-null whenever the control has
    /// pages, so <c>SelectedTab.Text</c> throws on an empty TabControl - and any translation of it
    /// would quietly return an empty string instead. The conditional form says what to do when
    /// there is no selection, so it is the only one with an answer.
    /// </para>
    /// </remarks>
    private static bool TryRewriteSelectedTabHeader(
        ConditionalAccessExpressionSyntax conditional, IRewriteTarget target, out string text)
    {
        text = "";

        if (conditional.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "SelectedTab" } selected
            || conditional.WhenNotNull is not MemberBindingExpressionSyntax { Name.Identifier.ValueText: "Text" }
            || !target.TryResolveControlField(selected.Expression, out var fieldName)
            || !target.TryResolveControlTypeName(fieldName, out var controlTypeName)
            || controlTypeName != "TabControl")
        {
            return false;
        }

        text = $"(({fieldName}.SelectedItem as TabItem)?.Header as string)";
        return true;
    }
}
