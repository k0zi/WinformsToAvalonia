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
/// A <c>BindingSource</c> handed its rows from code, and the model objects those rows are built from.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    /// <summary>`this.label1.Text = ...;` - the single most common statement in WinForms handlers.</summary>
    /// <summary>
    /// The collection wrappers a <c>BindingSource.DataSource</c> may be assigned, whose element
    /// order and duplicate handling an <c>ObservableCollection</c> reproduces exactly.
    /// </summary>
    /// <remarks>
    /// A whitelist rather than "any generic type": a <c>HashSet&lt;T&gt;</c> assigned here would
    /// drop duplicates and lose the order, so copying it element by element into an ordered
    /// collection is not the same program.
    /// </remarks>
    private static readonly HashSet<string> DataSourceCollectionTypes = new(StringComparer.Ordinal)
    {
        "BindingList", "List", "ObservableCollection", "Collection",
    };

    /// <summary>
    /// <c>bindingSource1.DataSource = new BindingList&lt;Row&gt; { new Row { A = 1 }, ... };</c> -
    /// the rows a WinForms form put behind its grid, translated into the ViewModel collection
    /// that replaced the BindingSource.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the one place an object initializer is read, and it is not the rewriter "learning
    /// initializers": every degree of freedom is closed by a fact this run already proved.
    /// It matches only as the right-hand side of a <c>DataSource</c> assignment the *designer*
    /// already turned into an <c>ItemsSource</c> binding; the element type must be one this run
    /// lifted into <c>Models/</c>, so its settable properties are read off the parsed declaration
    /// rather than guessed; every initializer name must be one of them; and every value must
    /// already translate on its own. <see cref="TryRewriteExpression"/> gains nothing.
    /// </para>
    /// <para>
    /// Anything else still refuses, and still stops the handler at that statement: a row type from
    /// a referenced assembly, a constructor argument, a nested initializer, a list built with
    /// <c>Add</c> calls or a loop, an initializer anywhere else in a body, and any DataSource that
    /// is not this literal shape.
    /// </para>
    /// </remarks>
    private static bool TryRewriteBindingSourceDataSource(
        AssignmentExpressionSyntax assignment, IRewriteTarget target, out RewrittenStatement rewritten)
    {
        rewritten = default;

        if (!assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
            || assignment.Left is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "DataSource" } left
            || !target.TryResolveControlField(left.Expression, out var sourceField)
            || !target.TryResolveDataSourceCollections(sourceField, out var collections)
            || assignment.Right is not ObjectCreationExpressionSyntax
            {
                Type: GenericNameSyntax generic,
                ArgumentList: null or { Arguments.Count: 0 },
                Initializer: { } initializer,
            }
            || !DataSourceCollectionTypes.Contains(generic.Identifier.ValueText)
            || generic.TypeArgumentList.Arguments is not [{ } elementType]
            || !initializer.IsKind(SyntaxKind.CollectionInitializerExpression))
        {
            return false;
        }

        var elementTypeName = RoslynTypeNameHelper.GetSimpleTypeName(elementType);

        // The plan settled the element type before any body was translated. Requiring exact
        // agreement is what keeps the emitted collection's declared type and this population from
        // ever drifting apart - a mismatch would be a CS0029 in the generated project.
        if (collections.Any(c => c.ElementTypeName != elementTypeName))
        {
            return false;
        }

        var settableProperties = collections[0].ElementPropertyNames.ToHashSet(StringComparer.Ordinal);

        var rows = new List<string>();
        foreach (var element in initializer.Expressions)
        {
            if (!TryRewriteModelConstruction(element, elementTypeName, settableProperties, target, out var rowText))
            {
                return false;
            }

            rows.Add(rowText);
        }

        var lines = new List<string>();
        foreach (var collection in collections)
        {
            var receiver = $"{ViewModelFieldName}.{collection.ViewModelPropertyName}";
            lines.Add($"{receiver}.Clear();");
            lines.AddRange(rows.Select(r => $"{receiver}.Add({r});"));
        }

        rewritten = new RewrittenStatement(
            string.Join("\n", lines),
            // The row type lives in the generated Models/ folder, which the View code-behind has
            // no reason to reference otherwise.
            RequiredUsings: collections[0].ElementTypeNamespace is { } modelNamespace ? [modelNamespace] : []);
        return true;
    }

    /// <summary>
    /// <c>new Row { A = x, B = y }</c> for a row type this run carried over - and nothing else.
    /// </summary>
    private static bool TryRewriteModelConstruction(
        ExpressionSyntax expression,
        string elementTypeName,
        IReadOnlySet<string> settable,
        IRewriteTarget target,
        out string text)
    {
        text = "";

        if (expression is not ObjectCreationExpressionSyntax
            {
                ArgumentList: null or { Arguments.Count: 0 },
                Initializer: { } initializer,
            } creation
            || RoslynTypeNameHelper.GetSimpleTypeName(creation.Type) != elementTypeName
            || !initializer.IsKind(SyntaxKind.ObjectInitializerExpression))
        {
            return false;
        }

        var assignments = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var member in initializer.Expressions)
        {
            if (member is not AssignmentExpressionSyntax
                {
                    Left: IdentifierNameSyntax { Identifier.ValueText: var propertyName },
                } memberAssignment
                || !memberAssignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                || !settable.Contains(propertyName)
                || !seen.Add(propertyName)
                || !TryRewriteExpression(memberAssignment.Right, target, out var valueText))
            {
                return false;
            }

            assignments.Add($"{propertyName} = {valueText}");
        }

        text = assignments.Count == 0
            ? $"new {elementTypeName}()"
            : $"new {elementTypeName} {{ {string.Join(", ", assignments)} }}";
        return true;
    }
}
