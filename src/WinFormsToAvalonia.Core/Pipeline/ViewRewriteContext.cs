using WinFormsToAvalonia.Core.Model;
using WinFormsToAvalonia.Core.Semantics;

namespace WinFormsToAvalonia.Core.Pipeline;

/// <summary>
/// What a View-side body translation may name besides the Form's own controls: everything the
/// planner settled before the bodies were translated, gathered in one place.
/// </summary>
/// <remarks>
/// The planner translates handlers, helpers and the constructor remainder against the same View,
/// and each of those used to pass the same seven to thirteen arguments in the same order. One
/// value built once per Form, then narrowed with <c>with</c> where a stage knows more (the
/// promoted helpers so far, the collections only handlers fill), keeps them from drifting apart.
/// </remarks>
public sealed record ViewRewriteContext
{
    private static readonly IReadOnlySet<string> NoNames = new HashSet<string>(StringComparer.Ordinal);

    public ViewNavigationContext Navigation { get; init; } = ViewNavigationContext.None;

    /// <summary>Timer components this run emitted as <c>DispatcherTimer</c> fields.</summary>
    public IReadOnlySet<string> DispatcherTimerFields { get; init; } = NoNames;

    /// <summary>Non-visual components that survive as plain .NET fields (see <c>ComponentFieldCatalog</c>).</summary>
    public IReadOnlySet<string> ComponentFields { get; init; } = NoNames;

    /// <summary>Code-behind fields the View carries over.</summary>
    public IReadOnlySet<string> PromotedFields { get; init; } = NoNames;

    /// <summary>Code-behind helpers already translated whole, so a body may call them.</summary>
    public IReadOnlyDictionary<string, HelperCallInfo> PromotedHelpers { get; init; } =
        new Dictionary<string, HelperCallInfo>(StringComparer.Ordinal);

    /// <summary>The public surface of every other converted View, by its WinForms type name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<ViewPropertyInfo>> ViewProperties { get; init; } =
        new Dictionary<string, IReadOnlyList<ViewPropertyInfo>>(StringComparer.Ordinal);

    /// <summary><c>NotifyIcon</c> fields, which live in <c>App.axaml</c> rather than on the View.</summary>
    public IReadOnlySet<string> TrayIconFields { get; init; } = NoNames;

    public IReadOnlyList<DataSourceBindingPlan> DataSourceBindings { get; init; } = [];

    public IReadOnlyList<ListViewRowsPlan> ListViewRows { get; init; } = [];

    public IReadOnlyList<CheckedListPlan> CheckedLists { get; init; } = [];

    /// <summary>The Form's class in the semantic model, when the project could be compiled.</summary>
    public SemanticClassScope? Semantics { get; init; }
}
