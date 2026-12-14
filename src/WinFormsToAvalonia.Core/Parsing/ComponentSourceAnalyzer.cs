using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WinFormsToAvalonia.Core.Model;

namespace WinFormsToAvalonia.Core.Parsing;

/// <param name="Files">The component's source files, already rewritten into the target namespace.</param>
/// <param name="Events">
/// The component's own events and the args type each carries, for the ones whose shape a
/// generated handler can be declared against. Read from the component's own declarations, since
/// nothing else knows them - an in-box component gets this from <c>ComponentFieldCatalog</c>.
/// </param>
public sealed record CarriedOverComponent(
    string ClassName,
    string TargetNamespace,
    IReadOnlyList<(string RelativePath, string Text)> Files,
    IReadOnlyDictionary<string, string> Events);

/// <summary>
/// Decides whether a <c>Component</c> the source project defines can be carried into the
/// generated project as-is.
/// </summary>
/// <remarks>
/// <para>
/// The same observation that produced <c>ComponentFieldCatalog</c>, applied to the user's own
/// class: a component deriving from <c>System.ComponentModel.Component</c> and touching no
/// WinForms type is plain .NET, and plain .NET compiles unchanged in an Avalonia project. So the
/// source is copied and the component gets a real field, instead of the whole artifact kind being
/// dropped with guidance.
/// </para>
/// <para>
/// The test is syntactic and deliberately over-rejects, because the cost is asymmetric: a
/// component wrongly refused is reported and left alone, exactly as before this existed, while one
/// wrongly accepted breaks the generated build - and this converter has no semantic model to be
/// sure with. Every simple name the file mentions is checked, not just the ones in type position:
/// a local called <c>Timer</c> will refuse the component, which is a false negative nobody is
/// harmed by.
/// </para>
/// </remarks>
public static class ComponentSourceAnalyzer
{
    public static bool TryCarryOver(
        DesignerFilePairing pairing,
        string targetNamespace,
        IReadOnlySet<string> winFormsTypeNames,
        IReadOnlySet<string> otherProjectClassNames,
        out CarriedOverComponent component,
        out string reason,
        SourceCache? sources = null)
    {
        sources ??= new SourceCache();
        component = null!;
        reason = "";

        var sourcePaths = new[] { pairing.PrimaryFilePath, pairing.DesignerFilePath }
            .OfType<string>()
            .Where(File.Exists)
            .ToList();

        if (sourcePaths.Count == 0)
        {
            reason = "its source file was not found";
            return false;
        }

        var files = new List<(string RelativePath, string Text)>();
        var events = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var path in sourcePaths)
        {
            var root = sources.Tree(path).GetRoot();

            if (root.ContainsDiagnostics)
            {
                reason = $"'{Path.GetFileName(path)}' did not parse cleanly";
                return false;
            }

            if (FindDisqualifyingName(root, pairing.ClassName, winFormsTypeNames, otherProjectClassNames) is { } offender)
            {
                reason = $"it mentions '{offender}', which does not come across";
                return false;
            }

            files.Add(($"Components/{Path.GetFileName(path)}", RewriteNamespace(root, targetNamespace)));

            foreach (var (eventName, argsTypeName) in DeclaredEvents(root))
            {
                events[eventName] = argsTypeName;
            }
        }

        component = new CarriedOverComponent(pairing.ClassName, targetNamespace, files, events);
        return true;
    }

    /// <summary>
    /// A model type declared <b>inside</b> a Form, lifted out into a file of its own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// WinForms forms routinely carry their row/model types as private nested classes. Those are
    /// plain .NET and survive the conversion perfectly well - but nested inside a class the
    /// conversion does not carry over, they were only ever preserved in the "NOT COMPILED"
    /// comment block, so the migrated code had nothing to name.
    /// </para>
    /// <para>
    /// The same safety rule as a carried-over component: a type that mentions anything which does
    /// not come across is refused rather than emitted broken. Visibility is raised twice over: a
    /// private nested type cannot be a top-level one, and the ViewModel's generated
    /// <c>ObservableCollection&lt;T&gt;</c> is a <c>public</c> property - a public member cannot
    /// expose an <c>internal</c> type (CS0053), which would be a build error in the *generated*
    /// project and nowhere else.
    /// </para>
    /// </remarks>
    public static bool TryCarryOverNestedType(
        TypeDeclarationSyntax declaration,
        string targetNamespace,
        IReadOnlySet<string> winFormsTypeNames,
        IReadOnlySet<string> otherProjectClassNames,
        out string source,
        out string reason)
    {
        source = "";
        reason = "";

        var typeName = declaration.Identifier.ValueText;

        if (FindDisqualifyingName(declaration, typeName, winFormsTypeNames, otherProjectClassNames) is { } offender)
        {
            reason = $"it mentions '{offender}', which does not come across";
            return false;
        }

        var lifted = declaration.WithModifiers(SyntaxFactory.TokenList(
            declaration.Modifiers
                .Where(m => !m.IsKind(SyntaxKind.PrivateKeyword)
                    && !m.IsKind(SyntaxKind.ProtectedKeyword)
                    && !m.IsKind(SyntaxKind.PublicKeyword)
                    && !m.IsKind(SyntaxKind.InternalKeyword))
                .Prepend(SyntaxFactory.Token(SyntaxKind.PublicKeyword))));

        source = $"namespace {targetNamespace};\n\n{lifted.NormalizeWhitespace().ToFullString()}\n";
        return true;
    }

    /// <summary>
    /// The public settable auto-properties of a carried-over type, in declaration order.
    /// </summary>
    /// <remarks>
    /// Deliberately narrow. This list is what an object initializer in a handler body is allowed
    /// to name, so anything whose assignment could run code of its own - a property with a real
    /// setter body, an <c>init</c>-only one, a field - is left out. A name that is not on this
    /// list makes the whole statement refuse, exactly as an unknown control property does.
    /// </remarks>
    public static IReadOnlyList<string> SettableAutoPropertyNames(TypeDeclarationSyntax declaration) =>
    [
        .. declaration.Members
            .OfType<PropertyDeclarationSyntax>()
            .Where(p => p.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword))
                && !p.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword))
                && p.AccessorList is not null
                && p.AccessorList.Accessors.Any(a =>
                    a.IsKind(SyntaxKind.SetAccessorDeclaration)
                    && a.Modifiers.Count == 0
                    && a.Body is null
                    && a.ExpressionBody is null))
            .Select(p => p.Identifier.ValueText),
    ];

    /// <summary>
    /// The first name in the file that this converter cannot promise survives: a WinForms
    /// namespace, a WinForms control type, or another class of this project that is not itself
    /// carried over.
    /// </summary>
    private static string? FindDisqualifyingName(
        SyntaxNode root,
        string ownClassName,
        IReadOnlySet<string> winFormsTypeNames,
        IReadOnlySet<string> otherProjectClassNames)
    {
        foreach (var directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            if (directive.Name?.ToString().StartsWith("System.Windows.Forms", StringComparison.Ordinal) == true)
            {
                return directive.Name.ToString();
            }
        }

        foreach (var qualified in root.DescendantNodes().OfType<QualifiedNameSyntax>())
        {
            if (qualified.ToString().StartsWith("System.Windows.Forms", StringComparison.Ordinal))
            {
                return qualified.ToString();
            }
        }

        foreach (var identifier in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            var name = identifier.Identifier.ValueText;
            if (name == ownClassName)
            {
                continue;
            }

            if (winFormsTypeNames.Contains(name) || otherProjectClassNames.Contains(name))
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>
    /// The component's events whose handler signature this converter can write down.
    /// </summary>
    /// <remarks>
    /// Only <c>EventHandler</c> and <c>EventHandler&lt;T&gt;</c>. A custom delegate would need its
    /// own signature read out, and a generated handler declared against the wrong one is a compile
    /// error in the generated project - so it is left unsubscribed instead, which is what happened
    /// to every component event before any of this existed.
    /// </remarks>
    private static IEnumerable<(string EventName, string ArgsTypeName)> DeclaredEvents(SyntaxNode root)
    {
        foreach (var declaration in root.DescendantNodes().OfType<EventFieldDeclarationSyntax>())
        {
            var type = declaration.Declaration.Type is NullableTypeSyntax nullable ? nullable.ElementType : declaration.Declaration.Type;

            var argsTypeName = type switch
            {
                IdentifierNameSyntax { Identifier.ValueText: "EventHandler" } => "EventArgs",
                GenericNameSyntax { Identifier.ValueText: "EventHandler", TypeArgumentList.Arguments: [var argument] } =>
                    RoslynTypeNameHelper.GetSimpleTypeName(argument),
                _ => null,
            };

            if (argsTypeName is null)
            {
                continue;
            }

            foreach (var variable in declaration.Declaration.Variables)
            {
                yield return (variable.Identifier.ValueText, argsTypeName);
            }
        }
    }

    /// <summary>
    /// Points the file at the generated project's namespace. Handles both the file-scoped and the
    /// block-scoped form, since a WinForms project of any age can contain either.
    /// </summary>
    private static string RewriteNamespace(SyntaxNode root, string targetNamespace)
    {
        var declaration = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault();
        if (declaration is null)
        {
            return root.ToFullString();
        }

        var renamed = declaration.WithName(
            SyntaxFactory.ParseName(targetNamespace).WithTriviaFrom(declaration.Name));

        return root.ReplaceNode(declaration, renamed).ToFullString();
    }
}
