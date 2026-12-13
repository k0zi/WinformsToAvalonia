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
/// The rewrite target for a ViewModel, where a control property is the <c>[ObservableProperty]</c> bound to it.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    private sealed class ViewModelTarget(
        IReadOnlyList<BoundPropertyPlan> boundProperties,
        FormModel formModel,
        IReadOnlyDictionary<string, HelperCallInfo> promotedHelpers) : IRewriteTarget
    {
        public ProjectStringResources ProjectStrings { get; set; } = ProjectStringResources.None;

        public ProjectSettingsAccess ProjectSettings { get; set; } = ProjectSettingsAccess.None;

        public LocalScope Locals { get; } = new();

        public BoundMethodBody? Semantics { get; set; }

        public RewriteRequirements Requirements { get; } = new();

        public Dictionary<string, string> DialogSelections { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> DialogSeeds { get; } = new(StringComparer.Ordinal);

        public bool AllowsWindowApis => false;

        /// <summary>A promoted command cannot touch EventArgs at all, so nothing here is cancellable.</summary>
        public bool AllowsAsync => true;

        public bool ReachesWindow => false;

        public string WindowExpression => "this";

        /// <summary>Never reached - a ViewModel refuses the file dialogs outright.</summary>
        public string StorageProviderExpression => "StorageProvider";

        /// <summary>A ViewModel has no business constructing Views; navigation needs a service.</summary>
        public bool TryResolveFormView(string winFormsTypeName, out FormViewInfo view)
        {
            view = null!;
            return false;
        }

        /// <summary>
        /// A ViewModel has no Views to reach into - the whole point of a promoted command is that
        /// it names nothing visual.
        /// </summary>
        public bool TryResolveViewProperty(string winFormsTypeName, string propertyName, bool forWrite) => false;

        /// <summary>
        /// Only the entries whose Avalonia member is a property this plan actually bound.
        /// <c>AppendText</c> qualifies - it is a write to <c>Text</c> wearing a method's clothes -
        /// while <c>Focus()</c> has no ViewModel form at all and refuses.
        /// </summary>
        public bool TryResolveControlMethod(
            string fieldName, string methodName, IReadOnlyList<string> arguments, out string statement)
        {
            statement = "";

            if (!formModel.Controls.TryGetValue(fieldName, out var control)
                || !VendorCanonicalMember(control, methodName, out methodName)
                || !ControlMethodCatalog.TryGet(control.ClrTypeName, methodName, out var method)
                || method.ArgumentCount != arguments.Count)
            {
                return false;
            }

            var bound = boundProperties.FirstOrDefault(p =>
                p.ControlFieldName == fieldName && p.AvaloniaPropertyName == method.AvaloniaMemberName);

            if (bound is null)
            {
                return false;
            }

            statement = string.Format(CultureInfo.InvariantCulture, method.StatementFormat, [bound.ViewModelPropertyName, .. arguments]);
            return true;
        }

        /// <summary>StorageProvider hangs off the TopLevel, which a ViewModel is not.</summary>
        public bool TryResolveFileDialog(string fieldName, out FileDialogKind kind)
        {
            kind = null!;
            return false;
        }

        /// <summary>Never asked: <see cref="TryResolveFileDialog"/> refuses every dialog here.</summary>
        public string FileDialogOptionsExpression(string fieldName, FileDialogKind kind) => $"new {kind.OptionsTypeName}()";

        /// <summary>The DispatcherTimer field lives on the View; a ViewModel cannot see it.</summary>
        public bool IsDispatcherTimerField(string fieldName) => false;

        /// <summary>Component fields live on the View too.</summary>
        public bool IsComponentField(string fieldName) => false;

        /// <summary>A ViewModel names no components at all.</summary>
        public bool TryResolveComponentTypeName(string fieldName, out string winFormsTypeName)
        {
            winFormsTypeName = "";
            return false;
        }

        /// <summary>A ViewModel has no elements, so nothing here maps to one.</summary>
        public bool TryResolveFallbackTemplate(string fieldName, out string templateKey)
        {
            templateKey = "";
            return false;
        }

        public bool IsMappedElement(string fieldName) => false;

        /// <summary>A promoted body names no elements, only ViewModel properties.</summary>
        public bool TryResolveMappedElementName(string fieldName, out string avaloniaElementName)
        {
            avaloniaElementName = "";
            return false;
        }

        /// <summary>Styling is an element concern, and a ViewModel has no elements.</summary>
        public bool SupportsStyleProperty(string fieldName, AvaloniaStyleProperties property) => false;

        /// <summary>
        /// A helper that moved to the ViewModel along with the command that calls it - which is
        /// only ever the case when the promotion analysis already proved the helper's whole body
        /// is expressible here.
        /// </summary>
        public bool TryResolveHelperCall(string methodName, int argumentCount, out HelperCallInfo helper) =>
            promotedHelpers.TryGetValue(methodName, out helper!) && helper.ParameterCount == argumentCount;

        /// <summary>The Form's own fields stay on the View.</summary>
        public bool IsPromotedField(string name) => false;

        /// <summary>A promoted handler has no sender - that is one of the promotion conditions.</summary>
        public bool TryResolveSenderCast(TypeSyntax castType, string localName, out string fieldName, out string statement)
        {
            fieldName = "";
            statement = "";
            return false;
        }

        public bool TryResolveSenderType(TypeSyntax type, string? localName, out string elementName)
        {
            elementName = "";
            return false;
        }

        public bool TryResolveSenderControl(ExpressionSyntax expression, out string fieldName)
        {
            fieldName = "";
            return false;
        }

        public bool TryResolveFormPaintLayer(out string fieldName)
        {
            fieldName = "";
            return false;
        }

        /// <summary>A promoted handler cannot use EventArgs at all - that is one of the promotion conditions.</summary>
        public bool TryResolveEventArgsMember(ExpressionSyntax receiver, string memberName, out string text)
        {
            text = "";
            return false;
        }

        public bool TryResolveEventArgsParameter(ExpressionSyntax expression, string argsTypeName, out string parameterName)
        {
            parameterName = "";
            return false;
        }

        public bool TryResolveControlField(ExpressionSyntax expression, out string fieldName)
        {
            fieldName = expression switch
            {
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name.Identifier.ValueText: var name } => name,
                IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                _ => "",
            };

            var candidate = fieldName;
            return candidate.Length > 0 && boundProperties.Any(p => p.ControlFieldName == candidate);
        }

        /// <summary>
        /// There is no control here: the only thing a promoted body may name is an
        /// [ObservableProperty] the plan created for it, which is exactly the set of
        /// BoundPropertyPlans - so nothing else can resolve, by construction.
        /// </summary>
        /// <remarks>
        /// No null-guard needed on reads, unlike the View: the generated [ObservableProperty] for
        /// a string is non-nullable and initialized to string.Empty.
        /// </remarks>
        /// <summary>A promoted body names no controls, only ViewModel properties.</summary>
        public bool TryResolveControlTypeName(string fieldName, out string winFormsTypeName)
        {
            winFormsTypeName = "";
            return false;
        }

        /// <summary>A ViewModel has no App to reach into - that is what promotion means.</summary>
        public bool TryResolveTrayIconAccessor(string fieldName, string winFormsPropertyName, out string text)
        {
            text = "";
            return false;
        }

        /// <summary>
        /// Never: a property whose value shape differs is not two-way bindable, so no promoted
        /// command can have been planned against one.
        /// </summary>
        public bool TryResolveWrittenProperty(
            ExpressionSyntax left, out BindablePropertyCatalog.BindableProperty property)
        {
            property = default;
            return false;
        }

        public bool TryResolveProperty(string fieldName, string winFormsPropertyName, bool forWrite, out string text)
        {
            text = "";

            // BoundPropertyPlan is keyed by the *Avalonia* property, so the WinForms name has to
            // go through the catalog first - with the control's own type, which only the
            // FormModel still knows at this point.
            if (!formModel.Controls.TryGetValue(fieldName, out var control)
                || !VendorCanonicalMember(control, winFormsPropertyName, out winFormsPropertyName)
                || !BindablePropertyCatalog.TryGet(control.ClrTypeName, winFormsPropertyName, out var bindable))
            {
                return false;
            }

            var bound = boundProperties.FirstOrDefault(p =>
                p.ControlFieldName == fieldName && p.AvaloniaPropertyName == bindable.AvaloniaPropertyName);

            if (bound is null)
            {
                return false;
            }

            text = bound.ViewModelPropertyName;
            return true;
        }
    }
}
