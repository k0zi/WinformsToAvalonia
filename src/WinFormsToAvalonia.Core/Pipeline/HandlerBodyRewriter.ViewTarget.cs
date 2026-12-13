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
/// The rewrite target for a View's code-behind, where control fields still exist.
/// </summary>
public sealed partial class HandlerBodyRewriter
{
    private sealed partial class ViewTarget(
        FormModel formModel,
        ControlMappingRegistry controlMappings,
        ViewNavigationContext navigation,
        HandlerSignature signature,
        IReadOnlySet<string> dispatcherTimerFields,
        IReadOnlySet<string> componentFields,
        IReadOnlyDictionary<string, HelperCallInfo> promotedHelpers,
        IReadOnlySet<string> promotedFields,
        IReadOnlyDictionary<string, IReadOnlyList<ViewPropertyInfo>> viewProperties,
        IReadOnlySet<string> trayIconFields,
        IReadOnlyList<DataSourceBindingPlan> dataSourceBindings,
        IReadOnlyList<ListViewRowsPlan> listViewRows,
        IReadOnlyList<CheckedListPlan> checkedLists) : IRewriteTarget
    {
        public ProjectStringResources ProjectStrings { get; set; } = ProjectStringResources.None;

        public ProjectSettingsAccess ProjectSettings { get; set; } = ProjectSettingsAccess.None;

        public bool IsView => true;

        public bool TryResolvePrintDocument(string fieldName, out string documentFieldName)
        {
            documentFieldName = "";

            if (!formModel.Controls.TryGetValue(fieldName, out var field))
            {
                return false;
            }

            if (field.ClrTypeName == "PrintDocument")
            {
                documentFieldName = fieldName;
                return true;
            }

            // `this.printPreviewDialog1.Document = this.printDocument1;` - the designer records
            // which document a dialog shows, so nothing has to be inferred from a handler.
            if (field.Properties.TryGetValue("Document", out var value)
                && value is PropertyValue.ControlReference(var documentField)
                && formModel.Controls.TryGetValue(documentField, out var document)
                && document.ClrTypeName == "PrintDocument")
            {
                documentFieldName = documentField;
                return true;
            }

            return false;
        }

        public bool TryResolveCheckedList(string controlField, out CheckedListPlan plan)
        {
            plan = checkedLists.FirstOrDefault(c =>
                string.Equals(c.ControlFieldName, controlField, StringComparison.Ordinal))!;

            return plan is not null;
        }

        public bool TryResolveDataSourceCollections(
            string bindingSourceField, out IReadOnlyList<DataSourceBindingPlan> plans)
        {
            plans =
            [
                .. dataSourceBindings.Where(b =>
                    string.Equals(b.SourceFieldName, bindingSourceField, StringComparison.Ordinal)),
            ];

            return plans.Count > 0;
        }

        public bool TryResolveListViewRows(string controlField, out ListViewRowsPlan plan)
        {
            plan = listViewRows.FirstOrDefault(r =>
                string.Equals(r.ControlFieldName, controlField, StringComparison.Ordinal))!;

            return plan is not null;
        }

        private readonly Dictionary<string, ControlModel> _senderAliases = new(StringComparer.Ordinal);

        public LocalScope Locals { get; } = new();

        public BoundMethodBody? Semantics { get; set; }

        public RewriteRequirements Requirements { get; } = new();

        public Dictionary<string, string> DialogSelections { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> DialogSeeds { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The generated method keeps the original parameter name, so a translated member reads
        /// naturally against the same `e` the developer wrote.
        /// </summary>
        public bool TryResolveEventArgsMember(ExpressionSyntax receiver, string memberName, out string text)
        {
            text = "";

            if (signature.EventArgsParameterName is not { } parameterName
                || receiver is not IdentifierNameSyntax { Identifier.ValueText: var receiverName }
                || receiverName != parameterName
                || !EventArgsMemberCatalog.TryGet(signature.EventArgsTypeName, memberName, out var member))
            {
                return false;
            }

            // A translation that needs the raising control is only possible when there is exactly
            // one - a shared handler has no single answer.
            if (member.NeedsSourceControl && signature.SourceControlFieldName is null)
            {
                return false;
            }

            text = string.Format(CultureInfo.InvariantCulture, member.Format, parameterName, signature.SourceControlFieldName);
            return true;
        }

        public bool TryResolveEventArgsParameter(ExpressionSyntax expression, string argsTypeName, out string parameterName)
        {
            parameterName = "";

            if (signature.EventArgsParameterName is not { } name
                || expression is not IdentifierNameSyntax { Identifier.ValueText: var referenced }
                || referenced != name
                || signature.EventArgsTypeName != argsTypeName)
            {
                return false;
            }

            parameterName = name;
            return true;
        }

        public bool AllowsWindowApis => true;

        /// <summary>
        /// A cancellable event is read the moment the handler returns, and an `async void` handler
        /// returns at its first <c>await</c>. WinForms could get away with this because its dialogs
        /// block; Avalonia's do not, so `e.Cancel = await …` compiles, looks right, and never
        /// cancels anything - the window is already gone when the await resumes.
        /// </summary>
        /// <remarks>
        /// Refusing the whole statement is the honest answer rather than emitting the Avalonia
        /// pattern for it (cancel first, await, close again if confirmed): that restructures the
        /// handler into something the original never said, and this converter does not invent
        /// control flow. The prefix rule still applies, so everything before it comes across.
        /// </remarks>
        public bool AllowsAsync => signature.EventArgsTypeName != "WindowClosingEventArgs";

        public bool ReachesWindow => navigation.ReachesWindow;

        public string WindowExpression => navigation.ResolvedWindowExpression;

        public string StorageProviderExpression => navigation.HostIsWindow
            ? "StorageProvider"
            : "TopLevel.GetTopLevel(this)!.StorageProvider";

        public bool TryResolveFormView(string winFormsTypeName, out FormViewInfo view) =>
            navigation.FormViews.TryGetValue(winFormsTypeName, out view!);

        public bool TryResolveControlField(ExpressionSyntax expression, out string fieldName)
        {
            // A local that aliases a control resolves to that control, so every path below this
            // one - properties, methods, the timer members - works through the alias unchanged.
            if (expression is IdentifierNameSyntax { Identifier.ValueText: var aliasName }
                && Locals.TryGetBinding(aliasName, out var binding)
                && binding is { Kind: LocalKind.Control, ControlFieldName: { } aliased })
            {
                fieldName = aliased;
                return true;
            }

            if (TryResolveSenderControl(expression, out fieldName))
            {
                return true;
            }

            fieldName = expression switch
            {
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name.Identifier.ValueText: var name } => name,
                IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                _ => "",
            };

            return fieldName.Length > 0 && TryGetControl(fieldName, out _);
        }

        public bool TryResolveVendorControlField(ExpressionSyntax expression, out string fieldName)
        {
            fieldName = expression switch
            {
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name.Identifier.ValueText: var name } => name,
                IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                _ => "",
            };

            return fieldName.Length > 0
                && !_senderAliases.ContainsKey(fieldName)
                && formModel.Controls.TryGetValue(fieldName, out var control)
                && control.VendorMembers is not null
                && !control.IsDesignerLocal;
        }

        /// <summary>
        /// The control still exists as an x:Name field, so the access survives - but only for a
        /// property with a proven Avalonia counterpart, on a control that really is that Avalonia
        /// element. A fallback control does not necessarily expose it.
        /// </summary>
        public bool TryResolveProperty(string fieldName, string winFormsPropertyName, bool forWrite, out string text)
        {
            text = "";

            if (!TryGetControlMember(fieldName, winFormsPropertyName, out var control, out winFormsPropertyName))
            {
                return false;
            }

            // A UserControl this project defines, hosted here as an element: its own public
            // surface is the vocabulary, not the catalog - the catalog only knows in-box types.
            // The name survives unchanged, because the generated View declares that same property.
            if (TryResolveViewProperty(control.ClrTypeName, winFormsPropertyName, forWrite))
            {
                text = $"{fieldName}.{winFormsPropertyName}";
                return true;
            }

            if (!BindablePropertyCatalog.TryGet(control.ClrTypeName, winFormsPropertyName, out var bindable)
                || !IsReachable(control, bindable.AvaloniaPropertyName))
            {
                return false;
            }

            // A three-state CheckBox reports Indeterminate as `Checked == true`, which no
            // coalescing of Avalonia's `bool?` reproduces - so it is refused rather than guessed.
            if (!forWrite
                && bindable.AvaloniaTypeName == "bool?"
                && control.Properties.TryGetValue("ThreeState", out var threeState)
                && threeState is PropertyValue.Literal { Value: true })
            {
                return false;
            }

            var access = $"{fieldName}.{bindable.AvaloniaPropertyName}";

            // A read has to come out as the type the WinForms expression had - Avalonia's member
            // is often nullable, or wider, where WinForms' was neither. The catalog says how.
            text = forWrite ? access : BindablePropertyCatalog.ReadExpression(access, bindable);
            return true;
        }

        /// <remarks>
        /// Resolved from the assignment target rather than passed in, so the write path asks the
        /// same question the read path does and the two cannot answer differently.
        /// </remarks>
        public bool TryResolveWrittenProperty(
            ExpressionSyntax left, out BindablePropertyCatalog.BindableProperty property)
        {
            property = default;

            return left is MemberAccessExpressionSyntax { Name.Identifier.ValueText: var propertyName } access
                && (TryResolveControlField(access.Expression, out var fieldName)
                    || TryResolveVendorControlField(access.Expression, out fieldName))
                && TryGetControlMember(fieldName, propertyName, out var control, out var canonical)
                && BindablePropertyCatalog.TryGet(control.ClrTypeName, canonical, out property);
        }

        public bool TryResolveFileDialog(string fieldName, out FileDialogKind kind)
        {
            kind = null!;

            return TryGetControl(fieldName, out var control)
                && FileDialogCatalog.TryGet(control.ClrTypeName, out kind);
        }

        public string FileDialogOptionsExpression(string fieldName, FileDialogKind kind) =>
            TryGetControl(fieldName, out var control)
                ? FileDialogOptions.Build(control, kind, StorageProviderExpression).Expression
                : $"new {kind.OptionsTypeName}()";

        /// <summary>
        /// Only the timers the plan actually emits count. A Timer with no Tick handler never
        /// becomes a field (the same evidence rule as everywhere else), so naming it here would
        /// produce code referring to something that does not exist.
        /// </summary>
        public bool IsDispatcherTimerField(string fieldName) => dispatcherTimerFields.Contains(fieldName);

        public bool IsComponentField(string fieldName) => componentFields.Contains(fieldName);

        public bool TryResolveControlTypeName(string fieldName, out string winFormsTypeName)
        {
            winFormsTypeName = TryGetControl(fieldName, out var control) ? control.ClrTypeName : "";
            return winFormsTypeName.Length > 0;
        }

        /// <remarks>
        /// The generated App is in the project's root namespace and the View in a child of it, so
        /// `App` resolves through the enclosing-namespace lookup with no using of its own - which
        /// is why this can be written without knowing what that namespace is called.
        /// </remarks>
        public bool TryResolveTrayIconAccessor(string fieldName, string winFormsPropertyName, out string text)
        {
            text = "";

            if (!trayIconFields.Contains(fieldName)
                || !TrayIconMemberCatalog.TryGet(winFormsPropertyName, out var avaloniaName))
            {
                return false;
            }

            text = $"App.{NamingConventions.Capitalize(fieldName)}.{avaloniaName}";
            return true;
        }

        public bool TryResolveComponentTypeName(string fieldName, out string winFormsTypeName)
        {
            winFormsTypeName = TryGetControl(fieldName, out var control) ? control.ClrTypeName : "";
            return winFormsTypeName.Length > 0;
        }

        public bool TryResolveFallbackTemplate(string fieldName, out string templateKey)
        {
            templateKey = "";

            if (!TryGetControl(fieldName, out var control))
            {
                return false;
            }

            var mapped = controlMappings.Map(control);
            templateKey = mapped is { Status: MappingStatus.Fallback, FallbackTemplateKey: { } key } ? key : "";
            return templateKey.Length > 0;
        }

        public bool IsMappedElement(string fieldName) =>
            TryGetControl(fieldName, out var control)
            && controlMappings.Map(control).Status is MappingStatus.Direct or MappingStatus.Fallback;

        public bool TryResolveMappedElementName(string fieldName, out string avaloniaElementName)
        {
            avaloniaElementName = TryGetControl(fieldName, out var control)
                && controlMappings.Map(control) is { Status: MappingStatus.Direct, AvaloniaElementName: { } name }
                ? name
                : "";

            return avaloniaElementName.Length > 0;
        }

        public bool TryResolveListItems(string fieldName, out bool hasDesignerItems)
        {
            hasDesignerItems = false;

            if (!TryGetControl(fieldName, out var control)
                || control.ClrTypeName is not ("ComboBox" or "ListBox")
                || !TryResolveMappedElementName(fieldName, out var element)
                || element != control.ClrTypeName
                || dataSourceBindings.Any(b => string.Equals(b.ControlFieldName, fieldName, StringComparison.Ordinal)))
            {
                return false;
            }

            hasDesignerItems = control.LiteralItems.Count > 0;
            return true;
        }

        /// <summary>
        /// Whether this control's target can carry a style group - the same question, and now the
        /// same answer, the emitter asks before writing the attribute.
        /// </summary>
        public bool SupportsStyleProperty(string fieldName, AvaloniaStyleProperties property)
        {
            if (!TryGetControl(fieldName, out var control))
            {
                return false;
            }

            var mapped = controlMappings.Map(control);

            // A bundled template is not a Direct mapping, but it is *ours*: what it exposes is a
            // known fact, the same argument that lets a fallback carry a bindable property.
            if (mapped.Status == MappingStatus.Fallback)
            {
                return AvaloniaStylePropertySupport
                    .ForFallbackTemplate(mapped.FallbackTemplateKey)
                    .HasFlag(property);
            }

            return mapped.Status == MappingStatus.Direct
                && AvaloniaStylePropertySupport.Supports(mapped.AvaloniaElementName, property);
        }

        public bool TryResolveHelperCall(string methodName, int argumentCount, out HelperCallInfo helper) =>
            promotedHelpers.TryGetValue(methodName, out helper!) && helper.ParameterCount == argumentCount;

        public bool IsPromotedField(string name) => promotedFields.Contains(name);

        public bool TryResolveViewProperty(string winFormsTypeName, string propertyName, bool forWrite) =>
            viewProperties.TryGetValue(winFormsTypeName, out var properties)
            && properties.FirstOrDefault(p => string.Equals(p.Name, propertyName, StringComparison.Ordinal))
                is { } property
            && (!forWrite || property.HasSetter);

        /// <summary>
        /// Every control this body may name: the View's own fields, plus any local a
        /// <c>(Button)sender</c> cast introduced for a handler wired to several of them.
        /// </summary>
        /// <remarks>
        /// A sender alias is a control for every purpose that matters here - which element it is,
        /// which of its members survive - it just has no field of its own, so the emitted text
        /// uses the local's name. Routing every lookup through here is what keeps the rest of the
        /// translation from having to know the difference.
        /// </remarks>
        /// <remarks>
        /// A vendor control is refused here: every shape-specific translation below this answers
        /// for the WinForms control by its own member names, and a vendor member that shares a name
        /// need not share a type (Telerik's float <c>RadTrackBar.Value</c>). Only the catalog
        /// lookups reach one, through <see cref="TryGetControlMember"/> and its proved list.
        /// </remarks>
        private bool TryGetControl(string name, out ControlModel control) =>
            TryGetAnyControl(name, out control) && control.VendorMembers is null;

        private bool TryGetAnyControl(string name, out ControlModel control) =>
            _senderAliases.TryGetValue(name, out control!)
            || formModel.Controls.TryGetValue(name, out control!)
            || formModel.RuntimeControls.TryGetValue(name, out control!);

        /// <summary>
        /// A control and the WinForms name of <paramref name="member"/> on it: as written for a
        /// WinForms control; for a vendor control only a member its catalog entry proved to have the
        /// same type, renamed (<c>IsChecked</c> → <c>Checked</c>) - anything else refuses.
        /// </summary>
        private bool TryGetControlMember(string name, string member, out ControlModel control, out string canonical)
        {
            canonical = member;
            if (!TryGetAnyControl(name, out control))
            {
                return false;
            }

            return control.VendorMembers is null || control.VendorMembers.TryGetValue(member, out canonical!);
        }

        /// <summary>
        /// <c>var button = (Button)sender!;</c> resolved to the control the local stands for.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Wired to exactly one control, <c>sender</c> provably *is* that control, so the local
        /// becomes another name for its field and the declaration disappears entirely.
        /// </para>
        /// <para>
        /// Wired to several - one handler on N buttons, which is how WinForms shares a handler at
        /// all - there is no single field to alias, so the cast survives, against the *Avalonia*
        /// element type. It is admissible only when every wired control maps to the same element:
        /// then the cast is exactly as valid as the original's was, and everything the body goes
        /// on to say about the local is checked against that one type. Mixed types stay refused -
        /// telling them apart is the whole reason such a handler reads `sender`.
        /// </para>
        /// <para>
        /// Either way the cast has to name the control's own WinForms type. A base type
        /// (<c>(Control)sender</c>) is refused rather than widened: the body is checked against
        /// the actual control regardless, so accepting the wider cast would only let the
        /// translated code claim something the original did not.
        /// </para>
        /// </remarks>
        public bool TryResolveSenderCast(TypeSyntax castType, string localName, out string fieldName, out string statement)
        {
            fieldName = "";
            statement = "";

            var castTypeName = RoslynTypeNameHelper.GetSimpleTypeName(castType);
            var sources = signature.SourceControlFieldNames
                .Select(f => TryGetControl(f, out var c) ? c : null)
                .OfType<ControlModel>()
                .ToList();

            if (sources.Count != signature.SourceControlFieldNames.Count
                || sources.Count == 0
                || sources.Any(c => c.ClrTypeName != castTypeName))
            {
                return false;
            }

            if (sources is [{ } single])
            {
                fieldName = single.FieldName;
                return true;
            }

            var elements = sources.Select(controlMappings.Map).ToList();
            if (elements.Any(m => m.Status != MappingStatus.Direct)
                || elements.Select(m => m.AvaloniaElementName).Distinct(StringComparer.Ordinal).Count() != 1)
            {
                return false;
            }

            _senderAliases[localName] = sources[0];
            RecordSenderCandidates(localName, sources);
            fieldName = localName;

            // `sender` is an `object?` on the Avalonia side, and the generated project enables
            // nullable - the null-forgiving operator is what keeps the cast warning-free.
            statement = $"var {localName} = ({elements[0].AvaloniaElementName})sender!;";
            return true;
        }

        /// <summary>
        /// <c>sender is Label label</c>, <c>sender is not Label label</c>, <c>sender is Label</c>.
        /// </summary>
        /// <remarks>
        /// Admissible on the same terms as a shared handler's cast (see <see cref="TryResolveSenderCast"/>):
        /// every wired control is of exactly the tested type and maps to one element. Then the test
        /// is as true of the Avalonia sender as it was of the WinForms one - always - so it is kept,
        /// against the element type, rather than reasoned away; and the pattern variable is a
        /// control for everything the body goes on to say about it.
        /// </remarks>
        public bool TryResolveSenderType(TypeSyntax type, string? localName, out string elementName)
        {
            elementName = "";
            var typeName = RoslynTypeNameHelper.GetSimpleTypeName(type);
            var sources = signature.SourceControlFieldNames
                .Select(f => TryGetControl(f, out var c) ? c : null)
                .OfType<ControlModel>()
                .ToList();

            if (sources.Count != signature.SourceControlFieldNames.Count
                || sources.Count == 0
                || sources.Any(c => c.ClrTypeName != typeName))
            {
                return false;
            }

            var elements = sources.Select(controlMappings.Map).ToList();
            if (elements.Any(m => m.Status != MappingStatus.Direct)
                || elements.Select(m => m.AvaloniaElementName).Distinct(StringComparer.Ordinal).Count() != 1)
            {
                return false;
            }

            if (elements[0].AvaloniaElementName is not { } avaloniaElement)
            {
                return false;
            }

            elementName = avaloniaElement;
            if (localName is not null)
            {
                _senderAliases[localName] = sources[0];
                RecordSenderCandidates(localName, sources);
                Locals.Declare(localName, LocalKind.Control, localName);
            }

            return true;
        }

        /// <summary>
        /// <c>((Button)sender)</c> or <c>(sender as Button)</c> used in place, in a handler wired to
        /// exactly one control: <c>sender</c> is that control, so the expression is its field.
        /// Wired to several there is no one field to name, and the shape stays refused - a local
        /// (<c>var b = (Button)sender;</c>) is how such a handler is translated.
        /// </summary>
        public bool TryResolveSenderControl(ExpressionSyntax expression, out string fieldName)
        {
            fieldName = "";
            while (expression is ParenthesizedExpressionSyntax parenthesized)
            {
                expression = parenthesized.Expression;
            }

            TypeSyntax? type = expression switch
            {
                CastExpressionSyntax cast when IsSender(cast.Expression) => cast.Type,
                BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AsExpression, Right: TypeSyntax asType } binary
                    when IsSender(binary.Left) => asType,
                _ => null,
            };

            return type is not null
                && signature.SourceControlFieldNames.Count == 1
                && TryResolveSenderCast(type, "", out fieldName, out _);
        }

        private static bool IsSender(ExpressionSyntax expression) =>
            StripSuppression(expression) is IdentifierNameSyntax { Identifier.ValueText: "sender" };

        public bool TryResolveFormPaintLayer(out string fieldName)
        {
            if (formModel.PaintLayers.TryGetValue("", out var layer))
            {
                fieldName = layer;
                return true;
            }

            fieldName = "";
            return false;
        }

        public bool TryResolveControlMethod(
            string fieldName, string methodName, IReadOnlyList<string> arguments, out string statement)
        {
            statement = "";

            // A container whose drawing moved onto a paint layer: invalidating the container itself
            // re-renders only its own chrome, never the layer inside it.
            if (methodName is "Invalidate" or "Refresh"
                && arguments.Count == 0
                && formModel.PaintLayers.TryGetValue(fieldName, out var layer))
            {
                fieldName = layer;
            }

            if (!TryGetControlMember(fieldName, methodName, out var control, out methodName)
                || !ControlMethodCatalog.TryGet(control.ClrTypeName, methodName, out var method)
                || method.ArgumentCount != arguments.Count
                // The member the *translation* touches, not the WinForms method it came from:
                // AppendText reaches Text, which a fallback template may well expose even though
                // it has no AppendText of its own.
                || !IsReachable(control, method.AvaloniaMemberName))
            {
                return false;
            }

            // The resolved access, not the field: `logTextBox.Text` here, the generated
            // `LogTextBoxText` on a ViewModel. Built directly rather than through
            // TryResolveProperty, because a compound assignment needs an assignable left-hand
            // side and the read path null-guards.
            statement = string.Format(CultureInfo.InvariantCulture, method.StatementFormat, [$"{fieldName}.{method.AvaloniaMemberName}", .. arguments]);
            return true;
        }

        /// <summary>
        /// A Direct-mapped element is the Avalonia control itself, so the catalog's answer is
        /// authoritative. A Fallback element is one of this repo's own templates, and only the
        /// members it demonstrably exposes are safe to touch.
        /// </summary>
        /// <summary>
        /// Whether a translated statement may touch this member of this control at all.
        /// </summary>
        /// <remarks>
        /// A target the AXAML emits without an <c>x:Name</c> - a DataGrid column, which is a
        /// description of a column rather than an element in the visual tree - has no field on the
        /// generated View, so naming it in code is a CS0103 there whatever the member is.
        /// </remarks>
        private bool IsReachable(ControlModel control, string avaloniaMemberName)
        {
            var mapped = controlMappings.Map(control);

            if (!mapped.SupportsName)
            {
                return false;
            }

            if (mapped.UnreachableBindableMembers.Contains(avaloniaMemberName, StringComparer.Ordinal))
            {
                return false;
            }

            return mapped.Status == MappingStatus.Direct
                || (mapped.Status == MappingStatus.Fallback
                    && FallbackControlMemberSupport.Exposes(mapped.FallbackTemplateKey, avaloniaMemberName));
        }
    }
}
