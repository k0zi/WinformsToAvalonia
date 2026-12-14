using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace WinFormsToAvalonia.Core.Semantics;

/// <summary>
/// One <see cref="SemanticModel"/> per tree of the project compilation.
/// </summary>
/// <remarks>
/// <see cref="Compilation.GetSemanticModel"/> builds a fresh model on every call, and a model's
/// binder caches live and die with it. Every stage that asks about a tree - which files are
/// carried, which packages are used, the dead usings, each field, signature and method body a
/// Form's plan binds, over and over across its fixed-point loops - asks the same model here.
/// </remarks>
internal sealed class SemanticModelCache(CSharpCompilation compilation)
{
    private readonly Dictionary<SyntaxTree, SemanticModel> _models = [];

    public SemanticModel For(SyntaxTree tree)
    {
        if (!_models.TryGetValue(tree, out var model))
        {
            model = compilation.GetSemanticModel(tree);
            _models[tree] = model;
        }

        return model;
    }
}
