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
/// The rewriter's own machinery: rewritten-statement records, local scopes, the requirements a translation records, and the target interface.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    private readonly record struct RewrittenStatement(
        string Text,
        IReadOnlyList<string>? RequiredUsings = null,
        IReadOnlyList<string>? RequiredFallbackKeys = null,
        bool RequiresAsync = false)
    {
        public IReadOnlyList<string> RequiredUsings { get; } = RequiredUsings ?? [];

        public IReadOnlyList<string> RequiredFallbackKeys { get; } = RequiredFallbackKeys ?? [];
    }

    /// <summary>What a translated local variable holds, which is what decides how it may be used.</summary>
    private enum LocalKind
    {
        /// <summary>
        /// A plain .NET value. Safe to take members of: a translatable initializer can only be
        /// built from literals, catalog properties and safe BCL statics, so its result is always
        /// a BCL value - the same argument that allows members of a control property.
        /// </summary>
        Value,

        /// <summary>A converted Form's View. Only the navigation calls are allowed on it.</summary>
        FormView,

        /// <summary>
        /// Another name for one of the form's controls - what `var button = (Button)sender;`
        /// declares in a handler wired to exactly one control. Everything a control field
        /// supports works through it, because it *is* that field.
        /// </summary>
        Control,

        /// <summary>
        /// A tree node an earlier `Nodes.Add` returned, emitted as a TreeViewItem. Only
        /// `Nodes.Add`/`Nodes.Clear` go through it - it is a node, not a control.
        /// </summary>
        TreeNode,

        /// <summary>
        /// A <c>YesNoCancel</c> message box's answer, as the bundled dialog's <c>bool?</c>. Only
        /// compared with <c>DialogResult</c> members (or switched on) - its WinForms type is gone.
        /// </summary>
        YesNoCancelAnswer,

        /// <summary>
        /// An array of controls this body created (<c>ToolStripItem[] items = { label };</c>),
        /// emitted as <c>Control[]</c>. Only a child collection's <c>AddRange</c> accepts it.
        /// </summary>
        ControlArray,

        /// <summary>
        /// A GDI+ <c>Pen</c> the body built, emitted as an Avalonia <c>Pen</c>. Only a drawing call's
        /// pen argument and the members HandlerBodyRewriter.DrawingTools.cs lists accept it.
        /// </summary>
        Pen,

        /// <summary>A GDI+ <c>SolidBrush</c> the body built, emitted as a <c>SolidColorBrush</c>; the fill-side twin of <see cref="Pen"/>.</summary>
        Brush,
    }

    /// <summary>
    /// One local: the control it aliases when it is a <see cref="LocalKind.Control"/>, or the
    /// WinForms type it was constructed from when it is a <see cref="LocalKind.FormView"/> - which
    /// is what says whose public surface `dialog.EnteredText` is asking about.
    /// </summary>
    /// <param name="VouchedType">
    /// For a <see cref="LocalKind.Value"/> built from a WinForms call the rewriter translated, the
    /// type it really has - which the semantic model, compiling without WinForms, cannot know.
    /// </param>
    private readonly record struct LocalBinding(
        LocalKind Kind, string? ControlFieldName = null, string? WinFormsTypeName = null, SpecialType VouchedType = SpecialType.None);

    /// <summary>
    /// The locals in scope while one body is translated. Block-scoped, so a declaration inside an
    /// `if` branch cannot leak past it - matching C#, and matching the fact that a branch is
    /// translated all-or-nothing.
    /// </summary>
    private sealed class LocalScope
    {
        private readonly List<Dictionary<string, LocalBinding>> _scopes = [new(StringComparer.Ordinal)];

        public void Push() => _scopes.Add(new Dictionary<string, LocalBinding>(StringComparer.Ordinal));

        public void Pop() => _scopes.RemoveAt(_scopes.Count - 1);

        public void Declare(
            string name,
            LocalKind kind,
            string? controlFieldName = null,
            string? winFormsTypeName = null,
            SpecialType vouchedType = SpecialType.None) =>
            _scopes[^1][name] = new LocalBinding(kind, controlFieldName, winFormsTypeName, vouchedType);

        public bool TryGet(string name, out LocalKind kind)
        {
            var found = TryGetBinding(name, out var binding);
            kind = binding.Kind;
            return found;
        }

        public bool TryGetBinding(string name, out LocalBinding binding)
        {
            for (var i = _scopes.Count - 1; i >= 0; i--)
            {
                if (_scopes[i].TryGetValue(name, out binding))
                {
                    return true;
                }
            }

            binding = default;
            return false;
        }
    }

    /// <summary>
    /// What the translation so far has obliged the generated method to do. Statements report this
    /// through <see cref="RewrittenStatement"/>; an *expression* has no such channel, so a
    /// translation like the dialog-result comparison - which introduces an `await` from inside a
    /// condition - records it here instead.
    /// </summary>
    /// <remarks>
    /// Mutable and scoped to a single Rewrite call. The top-level loop snapshots it before each
    /// statement and restores it if that statement turns out to be untranslatable, so a partially
    /// rewritten expression cannot leave the method marked `async` with nothing to await.
    /// </remarks>
    private sealed class RewriteRequirements
    {
        public bool RequiresAsync { get; set; }

        /// <summary>
        /// Whether any code came across verbatim through the semantic check. Not part of the
        /// snapshot: it only decides a <c>#nullable disable warnings</c>, which is harmless where
        /// it turns out not to be needed.
        /// </summary>
        public bool UsedPassThrough { get; set; }

        public HashSet<string> RequiredUsings { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Bundled templates an *expression* pulled in - the message-box comparison is the one
        /// that does, since it collapses a whole comparison into an awaited call.
        /// </summary>
        public HashSet<string> RequiredFallbackKeys { get; } = new(StringComparer.Ordinal);

        /// <summary>Dialog fields a body opened inline, so no separate method is generated for them.</summary>
        public HashSet<string> InlinedDialogFields { get; } = new(StringComparer.Ordinal);

        public (bool Async, string[] Usings, string[] Fallbacks, string[] Dialogs) Snapshot() =>
            (RequiresAsync, [.. RequiredUsings], [.. RequiredFallbackKeys], [.. InlinedDialogFields]);

        public void Restore((bool Async, string[] Usings, string[] Fallbacks, string[] Dialogs) snapshot)
        {
            RequiresAsync = snapshot.Async;
            RequiredUsings.Clear();
            RequiredUsings.UnionWith(snapshot.Usings);
            RequiredFallbackKeys.Clear();
            RequiredFallbackKeys.UnionWith(snapshot.Fallbacks);
            InlinedDialogFields.Clear();
            InlinedDialogFields.UnionWith(snapshot.Dialogs);
        }
    }

    /// <summary>
    /// The per-run state every <see cref="IRewriteTarget"/> carries the same way, whatever the body
    /// is being translated for - scoped to a single Rewrite call, like the target itself.
    /// </summary>
    private abstract class RewriteTargetState
    {
        public ProjectStringResources ProjectStrings { get; set; } = ProjectStringResources.None;

        public ProjectSettingsAccess ProjectSettings { get; set; } = ProjectSettingsAccess.None;

        public LocalScope Locals { get; } = new();

        public BoundMethodBody? Semantics { get; set; }

        public RewriteRequirements Requirements { get; } = new();

        public Dictionary<string, string> DialogSelections { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> DialogSeeds { get; } = new(StringComparer.Ordinal);

        public RewriteCheckpoint Checkpoint() => new(Requirements.Snapshot(), [.. DialogSeeds], [.. DialogSelections]);

        public void Rollback(RewriteCheckpoint checkpoint)
        {
            Requirements.Restore(checkpoint.Requirements);
            Reset(DialogSeeds, checkpoint.DialogSeeds);
            Reset(DialogSelections, checkpoint.DialogSelections);

            static void Reset(Dictionary<string, string> target, KeyValuePair<string, string>[] entries)
            {
                target.Clear();
                foreach (var (key, value) in entries)
                {
                    target[key] = value;
                }
            }
        }
    }

    /// <summary>
    /// Everything a translation attempt may have recorded on its target before it turned out to be
    /// untranslatable: the requirements, the dialog seeds waiting for their call and the dialog
    /// results in scope. Taken before an attempt and rolled back after a refusal, all three
    /// together - restoring only the requirements once let a refused statement keep a seed it had
    /// absorbed, or drop one it had spent.
    /// </summary>
    private readonly record struct RewriteCheckpoint(
        (bool Async, string[] Usings, string[] Fallbacks, string[] Dialogs) Requirements,
        KeyValuePair<string, string>[] DialogSeeds,
        KeyValuePair<string, string>[] DialogSelections)
    {
        public bool RequiresAsync => Requirements.Async;
    }

    /// <summary>Where the rewritten body is going to live, and what a control property means there.</summary>
    private interface IRewriteTarget
    {
        /// <summary>The project's string resources, set by the rewriter for each run.</summary>
        ProjectStringResources ProjectStrings { get; set; }

        /// <summary>The project's settings, set by the rewriter for each run.</summary>
        ProjectSettingsAccess ProjectSettings { get; set; }

        /// <summary>Locals declared so far. Mutable, and scoped to a single Rewrite call.</summary>
        LocalScope Locals { get; }

        /// <summary>The state to return to if what is translated next refuses - see <see cref="RewriteCheckpoint"/>.</summary>
        RewriteCheckpoint Checkpoint();

        void Rollback(RewriteCheckpoint checkpoint);

        /// <summary>The body bound to the semantic model, when the project could be compiled - null otherwise.</summary>
        BoundMethodBody? Semantics { get; set; }

        /// <summary>
        /// True for a View's code-behind, where <c>this</c> is a control with a dispatcher, a
        /// cursor and a visual tree - false in a ViewModel, which has none of them.
        /// </summary>
        bool IsView => false;

        /// <summary>What expression-level translations have obliged the method to do.</summary>
        RewriteRequirements Requirements { get; }

        /// <summary>
        /// While an inlined file-dialog branch is being translated, what that dialog's path
        /// property now reads as. Scoped to the branch, like the pattern variable it names.
        /// </summary>
        Dictionary<string, string> DialogSelections { get; }

        /// <summary>
        /// What a dialog was seeded with before it was shown, keyed by dialog field. WinForms
        /// spells that as an assignment to the component (<c>colorDialog1.Color = ...;</c>)
        /// *before* the ShowDialog; Avalonia's replacement takes it as an argument, so the
        /// statement is absorbed here and spent when the call is emitted.
        /// </summary>
        Dictionary<string, string> DialogSeeds { get; }

        /// <summary>False in a ViewModel, which has no Window to close and no dialog owner.</summary>
        bool AllowsWindowApis { get; }

        /// <summary>
        /// False where turning the handler <c>async</c> would change what it does, not just how it
        /// reads - see <see cref="ViewTarget.AllowsAsync"/>.
        /// </summary>
        bool AllowsAsync { get; }

        /// <summary>
        /// Whether a Window can be named from here at all. False in a ViewModel and in a converted
        /// UserControl; true both for a View that is the Window and for one that can reach it.
        /// </summary>
        bool ReachesWindow { get; }

        /// <summary>
        /// The Window as an expression - <c>this</c> where the View is one. Everything below
        /// writes <see cref="WindowMemberPrefix"/> rather than reading this directly, so the
        /// common case keeps emitting the bare call it always did.
        /// </summary>
        string WindowExpression { get; }

        /// <summary>What to put in front of a Window member: nothing, or `expr.`.</summary>
        string WindowMemberPrefix =>
            string.Equals(WindowExpression, "this", StringComparison.Ordinal) ? "" : $"{WindowExpression}.";

        /// <summary>
        /// How the file pickers are reached. <c>StorageProvider</c> hangs off the TopLevel, so the
        /// bare name only works where the View is one - a Window. Anywhere else it has to be
        /// walked up to, which is also true of a converted UserControl.
        /// </summary>
        string StorageProviderExpression { get; }

        /// <summary>Resolves a WinForms Form type name to the View this run generates for it.</summary>
        bool TryResolveFormView(string winFormsTypeName, out FormViewInfo view);

        /// <summary>`e.X` and friends, rewritten against the Avalonia args type. False in a ViewModel.</summary>
        bool TryResolveEventArgsMember(ExpressionSyntax receiver, string memberName, out string text);

        /// <summary>
        /// The handler's own EventArgs parameter, when <paramref name="expression"/> names it and
        /// its Avalonia args type is the one asked for - the check a whole-shape translation needs
        /// before it can trust what the parameter's members mean.
        /// </summary>
        bool TryResolveEventArgsParameter(ExpressionSyntax expression, string argsTypeName, out string parameterName);

        bool TryResolveControlField(ExpressionSyntax expression, out string fieldName);

        /// <summary>
        /// A vendor control's field - recognised only where the member after it is then checked
        /// against the control's proved list: a property read or write, a catalog method call.
        /// Every other path refuses a vendor control, since it answers by WinForms member names.
        /// </summary>
        bool TryResolveVendorControlField(ExpressionSyntax expression, out string fieldName)
        {
            fieldName = "";
            return false;
        }

        /// <param name="forWrite">True for an assignment target, where the expression must stay assignable.</param>
        bool TryResolveProperty(string fieldName, string winFormsPropertyName, bool forWrite, out string text);

        /// <summary>The WinForms type of a control this body may name, when it names one.</summary>
        bool TryResolveControlTypeName(string fieldName, out string winFormsTypeName);

        /// <summary>
        /// The Avalonia element a control was mapped to - which a per-instance mapper decides, so
        /// it cannot be read off the WinForms type alone. A ListView is the reason: it becomes a
        /// DataGrid or a ListBox depending on the instance.
        /// </summary>
        bool TryResolveMappedElementName(string fieldName, out string avaloniaElementName);

        /// <summary>
        /// A ComboBox or ListBox that stayed one, with its own <c>Items</c> - not a bound
        /// <c>ItemsSource</c>, whose collection Avalonia will not let code add to.
        /// <paramref name="hasDesignerItems"/> says whether the AXAML declares item elements: those
        /// are <c>ComboBoxItem</c>s rather than the strings WinForms held, so reading an item back
        /// or looking one up by value would mean something else.
        /// </summary>
        bool TryResolveListItems(string fieldName, out bool hasDesignerItems)
        {
            hasDesignerItems = false;
            return false;
        }

        /// <summary>
        /// A NotifyIcon this run emitted into App.axaml, reached through the accessor the
        /// generated App declares for it.
        /// </summary>
        bool TryResolveTrayIconAccessor(string fieldName, string winFormsPropertyName, out string text);

        /// <summary>
        /// The catalog entry behind a control-property assignment target, when there is one - what
        /// says whether the *value* needs rewriting as well as the name.
        /// </summary>
        bool TryResolveWrittenProperty(
            ExpressionSyntax left, out BindablePropertyCatalog.BindableProperty property);

        /// <summary>
        /// A property another converted View exposes for real - the whole vocabulary a body may
        /// use on a View that is not this one. Named after the *WinForms* type, since that is what
        /// the original body says.
        /// </summary>
        bool TryResolveViewProperty(string winFormsTypeName, string propertyName, bool forWrite);

        /// <summary>
        /// A control method with an exact Avalonia equivalent, given the call's already-translated
        /// arguments. The arity has to match: a different overload is a different method.
        /// </summary>
        bool TryResolveControlMethod(
            string fieldName, string methodName, IReadOnlyList<string> arguments, out string statement);

        /// <summary>The field's file-dialog kind, when it is one this converter can open inline.</summary>
        bool TryResolveFileDialog(string fieldName, out FileDialogKind kind);

        /// <summary>
        /// The options a resolved file dialog's picker opens with - its designer Title, Filter and
        /// the rest (<see cref="FileDialogOptions"/>), the same expression the generated helper uses.
        /// </summary>
        string FileDialogOptionsExpression(string fieldName, FileDialogKind kind);

        /// <summary>The bundled fallback template a field maps to, when it maps to one.</summary>
        bool TryResolveFallbackTemplate(string fieldName, out string templateKey);

        /// <summary>The field's WinForms type name, for the few rules keyed on the component itself.</summary>
        bool TryResolveComponentTypeName(string fieldName, out string winFormsTypeName);

        /// <summary>
        /// True when the field's *Avalonia* element really carries the given styling surface -
        /// the same question <c>AxamlEmitter</c> asks before emitting a style attribute, and for
        /// the same reason: a Panel has a Background but no Foreground, and an Image has neither.
        /// </summary>
        bool SupportsStyleProperty(string fieldName, AvaloniaStyleProperties property);

        /// <summary>
        /// True when the field really becomes a named element in the AXAML - so the generated View
        /// has a `Control`-typed field for it, which is what an API taking a control can be given.
        /// </summary>
        bool IsMappedElement(string fieldName);

        /// <summary>
        /// True when the field is a WinForms Timer this run emits as a real DispatcherTimer field,
        /// which is what makes it something a translated body may name at all.
        /// </summary>
        bool IsDispatcherTimerField(string fieldName);

        /// <summary>
        /// `(Button)sender` in a handler wired to exactly one control - which control that is.
        /// </summary>
        bool TryResolveSenderCast(TypeSyntax castType, string localName, out string fieldName, out string statement);

        /// <summary>
        /// `sender is Label label` - the Avalonia element every control the handler is wired to
        /// becomes, when they are all of that WinForms type; the pattern variable, when there is one,
        /// becomes a name for the control.
        /// </summary>
        bool TryResolveSenderType(TypeSyntax type, string? localName, out string elementName);

        /// <summary>
        /// `((Button)sender).Text` in a handler wired to exactly one control - that control's field.
        /// </summary>
        bool TryResolveSenderControl(ExpressionSyntax expression, out string fieldName);

        /// <summary>
        /// The paint surface a Form's own Paint handler was moved onto (<c>PaintLayerInserter</c>) -
        /// what a bare <c>Invalidate()</c> has to re-render.
        /// </summary>
        bool TryResolveFormPaintLayer(out string fieldName);

        /// <summary>
        /// The Avalonia element a <c>new T()</c> of this WinForms control becomes, when the body may
        /// create one at all (<see cref="RuntimeControlSupport"/>). False in a ViewModel.
        /// </summary>
        bool TryResolveRuntimeControlType(string winFormsTypeName, out string avaloniaElementName)
        {
            avaloniaElementName = "";
            return false;
        }

        /// <summary>Makes <paramref name="localName"/> a control of <paramref name="winFormsTypeName"/> the body created.</summary>
        void DeclareRuntimeControl(string localName, string winFormsTypeName)
        {
        }

        /// <summary>
        /// True for a control the body created - a local it declared, or a runtime-control field
        /// (<see cref="FormModel.RuntimeControls"/>) - which is the only kind it may hand to a parent:
        /// a designer control already has one, and Avalonia throws where WinForms re-parented.
        /// </summary>
        bool IsRuntimeControl(string fieldName, out bool isField)
        {
            isField = false;
            return false;
        }

        /// <summary>
        /// The Avalonia children collection a WinForms child collection (<c>Controls</c> or a
        /// strip's <c>Items</c>) became, for a control field - or for the View itself when
        /// <paramref name="ownerField"/> is null.
        /// </summary>
        bool TryResolveChildCollection(string? ownerField, string collectionName, out string childrenExpression)
        {
            childrenExpression = "";
            return false;
        }

        /// <summary>
        /// True when the control is laid out by a Canvas this run emitted, so its WinForms
        /// <c>Location</c>/<c>Size</c> are the Canvas attached properties and Width/Height.
        /// </summary>
        bool IsCanvasPositioned(string fieldName) => false;

        /// <summary>
        /// True when a handler may hand this grid its rows: a designer <c>DataGridView</c> with no
        /// designer <c>DataSource</c> (that one is already a binding). <paramref name="enableAutoGenerate"/>
        /// says the original generated its columns, which Avalonia does only when asked.
        /// </summary>
        bool TryResolveGridItemsSource(string fieldName, out bool enableAutoGenerate)
        {
            enableAutoGenerate = false;
            return false;
        }

        /// <summary>
        /// A <c>TableLayoutPanel</c> whose cells a body may ask about - see
        /// HandlerBodyRewriter.TableLayout.cs for what makes one admissible.
        /// </summary>
        bool TryResolveTableLayout(ExpressionSyntax receiver, out TableLayoutTarget layout)
        {
            layout = null!;
            return false;
        }

        /// <summary>
        /// Every designer control <paramref name="expression"/> may stand for - one for a field, the
        /// wired controls for a shared handler's <c>sender</c> local - and the text naming it.
        /// </summary>
        bool TryResolveControlCandidates(ExpressionSyntax expression, out string text, out IReadOnlyList<string> fieldNames)
        {
            text = "";
            fieldNames = [];
            return false;
        }

        /// <summary>A local that is one of <paramref name="layout"/>'s children, which one decided at run time.</summary>
        void DeclareTableChildAlias(string localName, TableLayoutTarget layout)
        {
        }

        /// <summary>
        /// True when the field is a non-visual component this run emits as a real field of the
        /// same, unchanged .NET type - so anything the body says about it is ordinary .NET.
        /// </summary>
        bool IsComponentField(string fieldName);

        /// <summary>
        /// A code-behind helper method this run emits as real, compiling code - and therefore one
        /// a translated body may call.
        /// </summary>
        bool TryResolveHelperCall(string methodName, int argumentCount, out HelperCallInfo helper);

        /// <summary>
        /// A private field of the original Form this run carries over as real code, and therefore
        /// one a translated body may read and write.
        /// </summary>
        bool IsPromotedField(string name);

        /// <summary>
        /// The ViewModel collections that replaced a <c>BindingSource</c>, by the BindingSource's
        /// own field name. False on a target that cannot name a ViewModel collection at all.
        /// </summary>
        bool TryResolveDataSourceCollections(
            string bindingSourceField, out IReadOnlyList<DataSourceBindingPlan> plans)
        {
            plans = [];
            return false;
        }

        /// <summary>
        /// The bundled print document a field is, or the one a print dialog was pointed at
        /// through its designer <c>Document</c> property.
        /// </summary>
        bool TryResolvePrintDocument(string fieldName, out string documentFieldName)
        {
            documentFieldName = "";
            return false;
        }

        /// <summary>
        /// The ViewModel collection a CheckedListBox's rows live in, each carrying a caption and
        /// a tick.
        /// </summary>
        bool TryResolveCheckedList(string controlField, out CheckedListPlan plan)
        {
            plan = null!;
            return false;
        }

        /// <summary>
        /// The ViewModel collection a Details-mode ListView's rows live in, and how many columns
        /// a row must have.
        /// </summary>
        /// <remarks>
        /// Both this and <see cref="TryResolveDataSourceCollections"/> are false on
        /// <c>ViewModelTarget</c>, and not as an oversight: a promoted <c>[RelayCommand]</c> only
        /// exists when every statement was proved to touch nothing but bindable properties, which
        /// neither of these shapes is. So a handler that fills a grid stays in code-behind, where
        /// the View can name its own ViewModel field.
        /// </remarks>
        bool TryResolveListViewRows(string controlField, out ListViewRowsPlan plan)
        {
            plan = null!;
            return false;
        }
    }
}
