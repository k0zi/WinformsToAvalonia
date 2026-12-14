using System.Text;
using WinFormsToAvalonia.Core.Mapping;
using WinFormsToAvalonia.Core.Model;
using WinFormsToAvalonia.Core.Pipeline;

namespace WinFormsToAvalonia.Core.Emission;

/// <summary>
/// Emits one Form's View code-behind (.axaml.cs): the constructor Avalonia needs, one real
/// method per event handler that stayed event-driven (per <see cref="FormMigrationPlan"/>),
/// the preserved non-handler members, and - unless skipped - the leftover original file as a
/// trailing comment.
/// </summary>
/// <remarks>
/// <para>
/// Every generated handler has the correct Avalonia signature and is subscribed (from AXAML, by
/// AxamlEmitter), but its <em>body</em> is never re-emitted as compiling code: WinForms API calls
/// like <c>treeView1.Nodes.Add(...)</c> or <c>MessageBox.Show(...)</c> would not compile against
/// Avalonia. Instead the original body sits inside the method as a comment, followed by a
/// <see cref="NotImplementedException"/>. The generated project therefore always builds, and the
/// unit of migration is one method a developer can open and rewrite in place - rather than a
/// single file-sized comment block at the bottom of the class.
/// </para>
/// <para>
/// The one real correctness hazard is a literal <c>*/</c> inside the original source, which would
/// close the comment early and break the build; it is neutralized to <c>* /</c> before embedding.
/// </para>
/// </remarks>
public sealed class ViewCodeBehindEmitter
{
    public string EmitViewCodeBehind(
        string rootNamespace,
        string relativeFolder,
        string viewClassName,
        string viewModelClassName,
        FormMigrationPlan plan,
        RawCodeBehind? rawCodeBehind,
        WinFormsArtifactKind artifactKind = WinFormsArtifactKind.Form,
        ViewRootKind? rootKind = null)
    {
        var root = rootKind ?? artifactKind.DefaultRootKind();
        var ns = NamingConventions.NamespaceOf($"{rootNamespace}.Views", relativeFolder);
        var viewModelNamespace = NamingConventions.NamespaceOf($"{rootNamespace}.ViewModels", relativeFolder);

        var sb = new StringBuilder();
        void Line(string text = "") => sb.Append(text).Append('\n');

        // A namespace can be asked for from several places at once - the fixed set below, an
        // EventArgs type, a translated statement - so they go through one gate. A duplicate
        // using is not fatal, but it is noise in a file a human is expected to read and edit.
        var emittedUsings = new HashSet<string>(StringComparer.Ordinal);
        void Using(string namespaceName)
        {
            if (emittedUsings.Add(namespaceName))
            {
                Line($"using {namespaceName};");
            }
        }

        // Code that came across verbatim (a semantically proven statement, a carried field of a
        // named type) was written without nullable reference types in mind; the generated project
        // enables them, and reporting warnings the original never had would break the
        // warning-free build. Annotations stay on, so the generated `object? sender` is still fine.
        if (UsesSemanticPassThrough(plan))
        {
            Line("#nullable disable warnings");
        }

        foreach (var namespaceName in Usings(plan, rootNamespace, ns, viewModelNamespace))
        {
            Using(namespaceName);
        }

        Line();
        Line($"namespace {ns};");
        Line();
        // Must match the AXAML root element AxamlEmitter chose for the same artifact - a
        // partial class whose base type disagrees with its .axaml root is an AVLN2000 error.
        var baseTypeName = root.ElementName();

        // Windows-only components are declared and used all over this class - the field, the
        // constructor, and whichever handlers touch them - so the platform analyser is silenced
        // for the file rather than at each site. Scoped to the one file that needs it, never the
        // project, and the conversion report names every component this covers: the generated app
        // compiles everywhere and throws at these points off Windows.
        var windowsOnly = plan.Components.Where(c => c.WindowsOnly).Select(c => c.ClrTypeName).Distinct(StringComparer.Ordinal).ToList();
        var eagerComponents = plan.Components.Where(c => !c.WindowsOnly).ToList();
        var lazyComponents = plan.Components.Where(c => c.WindowsOnly).ToList();
        if (windowsOnly.Count > 0)
        {
            Line($"// This view uses {string.Join(", ", windowsOnly)}, which .NET marks as Windows-only.");
            Line("// The generated project targets net10.0 so it builds everywhere; these calls throw elsewhere.");
            Line("#pragma warning disable CA1416");
            Line();
        }

        Line($"public partial class {viewClassName} : {baseTypeName}");
        Line("{");

        EmitFields(Line, plan, viewModelClassName, eagerComponents, lazyComponents);

        EmitConstructor(Line, plan, viewClassName, viewModelClassName, eagerComponents, root);

        EmitMembers(Line, plan, rawCodeBehind, root, lazyComponents);

        Line("}");

        if (windowsOnly.Count > 0)
        {
            Line();
            Line("#pragma warning restore CA1416");
        }

        return sb.ToString();
    }

    /// <summary>The field a handler reads to know the View has finished initializing.</summary>
    private const string InitializationGuardFieldName = "w2aInitialized";

    /// <summary>Every namespace the file needs, in the order it lists them; the caller drops repeats.</summary>
    private static IEnumerable<string> Usings(FormMigrationPlan plan, string rootNamespace, string ns, string viewModelNamespace)
    {
        yield return "System";
        if (plan.FileDialogs.Count > 0 || plan.PromotedHelpers.Any(h => h.IsAsync))
        {
            yield return "System.Threading.Tasks";
        }

        yield return "Avalonia.Controls";
        yield return "Avalonia.Input";
        yield return "Avalonia.Interactivity";
        if (plan.FileDialogs.Count > 0)
        {
            yield return "Avalonia.Platform.Storage";
        }

        if (plan.Timers.Count > 0)
        {
            yield return "Avalonia.Threading";
        }

        foreach (var namespaceName in ExtraEventArgsNamespaces(plan))
        {
            yield return namespaceName;
        }

        // The non-visual components emitted as real fields, and the .NET args types their
        // events carry.
        foreach (var namespaceName in ComponentNamespaces(plan))
        {
            yield return namespaceName;
        }

        // Namespaces the translated handler statements need - the desktop lifetime behind
        // Application.Exit(), or another Form's View for a navigation call. Only what this plan
        // actually emitted, and never this View's own namespace, so no View gets a stray using.
        foreach (var namespaceName in plan.RequiredUsings.Where(n => !string.Equals(n, ns, StringComparison.Ordinal)))
        {
            yield return namespaceName;
        }

        if (plan.RequiredFallbackKeys.Count > 0)
        {
            yield return $"{rootNamespace}.Controls";
        }

        yield return $"{rootNamespace}.Generated";
        yield return viewModelNamespace;
    }

    /// <summary>The View's fields: timers, components, carried code-behind fields and the guards the plan needs.</summary>
    private static void EmitFields(
        Action<string> line,
        FormMigrationPlan plan,
        string viewModelClassName,
        IReadOnlyList<ComponentFieldPlan> eagerComponents,
        IReadOnlyList<ComponentFieldPlan> lazyComponents)
    {
        foreach (var timer in plan.Timers)
        {
            line($"    private readonly DispatcherTimer {timer.FieldName};");
        }

        foreach (var component in eagerComponents)
        {
            line($"    private readonly {component.ClrTypeName} {component.FieldName} = new();");
        }

        // A Windows-only component gets a *backing* field here and is built on first use below.
        // Constructing it eagerly would run in this constructor, which Avalonia calls before the
        // first window appears - so `new EventLog()` on Linux took the whole app down at startup
        // rather than at the point the original code used it.
        foreach (var component in lazyComponents)
        {
            line($"    private {component.ClrTypeName}? _{component.FieldName};");
        }

        // The Form's own backing fields, carried over so the helpers that maintain them can be
        // real code rather than a comment.
        // Only part of the code that used them may have come across, so "never used" and "never
        // assigned" are statements about this conversion, not about the program - and a generated
        // project has to build warning-free. Found by the real-world corpus, whose forms keep state
        // in fields their un-migrated handlers maintain.
        if (plan.PromotedFields.Count > 0)
        {
            line("#pragma warning disable CS0169, CS0414, CS0649 // used by handler code that is not migrated yet");
        }

        foreach (var field in plan.PromotedFields)
        {
            var modifiers = field.ModifiersText.Length > 0 ? field.ModifiersText + " " : "";
            var initializer = field.InitializerText is { } value ? $" = {value}"
                : NeedsNullForgivingDefault(field) ? " = default!"
                : "";
            line($"    private {modifiers}{field.TypeText} {field.Name}{initializer};");
        }

        if (plan.PromotedFields.Count > 0)
        {
            line("#pragma warning restore CS0169, CS0414, CS0649");
        }

        // Set by the close-confirmation rewrite before it closes the window itself, and read on
        // the way back in so the second pass does not ask again.
        if (plan.RequiresCloseGuard)
        {
            line($"    private bool {HandlerBodyRewriter.CloseGuardFieldName};");
        }

        // Avalonia raises some events while the AXAML is still being populated - a TabControl
        // selects its first tab as it initializes - and the x:Name fields do not exist until
        // InitializeComponent returns. WinForms had no such window, so a handler firing this
        // early is an artifact of the conversion rather than something the original did.
        if (plan.RequiresInitializationGuard)
        {
            line($"    private bool {InitializationGuardFieldName};");
        }

        // A handler that populates a ViewModel collection has to name the ViewModel, and
        // `DataContext` is typed `object`. Emitted only when the plan actually has such a
        // collection, so every other generated View stays exactly what it was.
        if (plan.RequiresViewModelField)
        {
            line($"    private readonly {viewModelClassName} {HandlerBodyRewriter.ViewModelFieldName} = new();");
        }

        if (plan.Timers.Count > 0 || plan.Components.Count > 0 || plan.PromotedFields.Count > 0
            || plan.RequiresCloseGuard || plan.RequiresInitializationGuard || plan.RequiresViewModelField)
        {
            line("");
        }
    }

    /// <summary>
    /// The constructor: InitializeComponent, the DataContext, every subscription the AXAML cannot
    /// carry, then what translated of the original constructor.
    /// </summary>
    private static void EmitConstructor(
        Action<string> line,
        FormMigrationPlan plan,
        string viewClassName,
        string viewModelClassName,
        IReadOnlyList<ComponentFieldPlan> eagerComponents,
        ViewRootKind root)
    {
        line($"    public {viewClassName}()");
        line("    {");
        line("        InitializeComponent();");
        line(plan.RequiresViewModelField
            ? $"        DataContext = {HandlerBodyRewriter.ViewModelFieldName};"
            : $"        DataContext = new {viewModelClassName}();");

        foreach (var component in eagerComponents)
        {
            if (component.Initializers.Count == 0 && component.Subscriptions.Count == 0)
            {
                continue;
            }

            line("");
            foreach (var initializer in component.Initializers)
            {
                line($"        {component.FieldName}.{initializer};");
            }

            foreach (var (eventName, handlerMethodName) in component.Subscriptions)
            {
                line($"        {component.FieldName}.{eventName} += {handlerMethodName};");
            }
        }

        foreach (var timer in plan.Timers)
        {
            line("");
            line($"        {timer.FieldName} = new DispatcherTimer {{ Interval = TimeSpan.FromMilliseconds({timer.IntervalMilliseconds}) }};");
            line($"        {timer.FieldName}.Tick += {timer.TickHandlerMethodName};");
            if (timer.StartImmediately)
            {
                line($"        {timer.FieldName}.Start();");
            }
        }

        // A NotifyIcon has no element in this View - its TrayIcon lives in App.axaml, reached
        // through the accessor the generated App declares for it. Only tray icons whose icon file
        // resolved get one, and the planner has already suppressed the rest.
        foreach (var (fieldName, avaloniaEventName, handlerMethodName) in plan.TrayIconSubscriptions)
        {
            line("");
            line($"        App.{NamingConventions.Capitalize(fieldName)}.{avaloniaEventName} += {handlerMethodName};");
        }

        // WinForms' CheckOnClick: the item flips its own tick before raising Click. Avalonia's
        // MenuItem does not, so the View does - subscribed first, so the item's own Click handlers,
        // chained just below rather than wired in the AXAML, read the state after the click.
        foreach (var fieldName in plan.CheckOnClickToggles)
        {
            line("");
            line($"        {fieldName}.Click += (_, _) => {fieldName}.IsChecked = !{fieldName}.IsChecked;");
        }

        // Keyboard handlers in the tunnelling phase, so they run before the control acts on the key -
        // the WinForms order (FormMigrationPlan.TunnelEventSubscriptions).
        foreach (var (fieldName, routedEventName, handlerMethodName) in plan.TunnelEventSubscriptions)
        {
            line("");
            var receiver = fieldName is null ? "" : $"{fieldName}.";
            line($"        {receiver}AddHandler({routedEventName}, {handlerMethodName}, RoutingStrategies.Tunnel);");
        }

        // Events the AXAML cannot carry: a bundled template's own CLR event, and the loser of two
        // WinForms events that mapped onto one Avalonia event (only the attribute is exclusive).
        foreach (var (fieldName, avaloniaEventName, handlerMethodName) in plan.ConstructorEventSubscriptions)
        {
            line("");
            line($"        {fieldName}.{avaloniaEventName} += {handlerMethodName};");
        }

        // The View's own: a second handler on an event whose one attribute the first one took.
        foreach (var (avaloniaEventName, handlerMethodName) in plan.ChainedRootEventSubscriptions
                     .Where(e => root == ViewRootKind.Window || !WindowOnlyEventCatalog.IsWindowOnly(e.AvaloniaEventName)))
        {
            line("");
            line($"        {avaloniaEventName} += {handlerMethodName};");
        }

        // What the BindingNavigator's own buttons did in WinForms. Subscribed here rather than
        // through a XAML Click attribute because there is no handler method to point at: the
        // behaviour belongs to the framework, and the clamping to the fallback control.
        foreach (var navigator in plan.BindingNavigators.Where(n => n.Buttons.Count > 0))
        {
            line("");
            foreach (var button in navigator.Buttons)
            {
                line($"        {button.ButtonFieldName}.Click += (_, _) => "
                    + $"{navigator.ControlFieldName}.{button.MethodName}();");
            }
        }

        // The original constructor's own work, as far as it translated - after everything the
        // generated constructor sets up, which is where InitializeComponent() left it in WinForms.
        if (plan.ConstructorRewrite is { MigratedStatements.Count: > 0 } constructorRewrite)
        {
            line("");
            foreach (var statement in constructorRewrite.MigratedStatements)
            {
                line(Indent(statement, "        "));
            }
        }

        if (plan.ConstructorExtraStatements.Count > 0)
        {
            line("");
            line("        /* ORIGINAL WINFORMS CONSTRUCTOR STATEMENTS - TODO(Winforms2Avalonia): migrate.");
            foreach (var statement in plan.ConstructorExtraStatements)
            {
                line($"           {EscapeForBlockComment(statement)}");
            }

            line("        */");
        }

        // Last, so everything the constructor does still counts as initialization.
        if (plan.RequiresInitializationGuard)
        {
            line("");
            line($"        {InitializationGuardFieldName} = true;");
        }

        line("    }");
    }

    /// <summary>Everything after the constructor, in reading order: surface, handlers, helpers, preserved source.</summary>
    private static void EmitMembers(
        Action<string> line,
        FormMigrationPlan plan,
        RawCodeBehind? rawCodeBehind,
        ViewRootKind root,
        IReadOnlyList<ComponentFieldPlan> lazyComponents)
    {
        foreach (var component in lazyComponents)
        {
            line("");
            EmitLazyComponent(line, component);
        }

        // The View's public surface. Before the handlers, because that is where a property
        // belongs - and because a handler in another View names these, not the other way round.
        foreach (var property in plan.PromotedProperties)
        {
            line("");
            EmitPromotedProperty(line, property);
        }

        // A handler the wrapper Window forwards into is called from another class, so it cannot
        // stay private. Only those, and only when there is a wrapper - see WindowOnlyEventCatalog.
        var forwardedHandlers = root == ViewRootKind.Window
            ? new HashSet<string>(StringComparer.Ordinal)
            : plan.XamlEventAttributesFor(null)
                .Concat(plan.ChainedRootEventSubscriptions)
                .Where(e => WindowOnlyEventCatalog.IsWindowOnly(e.Item1))
                .Select(e => e.Item2)
                .ToHashSet(StringComparer.Ordinal);

        foreach (var handler in plan.CodeBehindHandlers)
        {
            line("");
            EmitHandler(line, handler, forwardedHandlers.Contains(handler.MethodName));
        }

        foreach (var dialog in plan.FileDialogs)
        {
            line("");
            EmitFileDialogMethod(line, dialog, root);
        }

        foreach (var helper in plan.PromotedHelpers)
        {
            line("");
            EmitPromotedHelper(line, helper);
        }

        if (plan.PreservedMembers.Count > 0)
        {
            line("");
            line("    /* ORIGINAL WINFORMS MEMBERS - NOT COMPILED, PRESERVED FOR MANUAL MIGRATION");
            foreach (var member in plan.PreservedMembers)
            {
                line("");
                line(Indent(EscapeForBlockComment(member.SourceText), "    "));
            }

            line("    */");
        }

        if (rawCodeBehind is not null)
        {
            line("");
            line("    /* ORIGINAL WINFORMS CODE-BEHIND - NOT COMPILED, PRESERVED FOR REFERENCE");
            line($"       Original file: {Path.GetFileName(rawCodeBehind.OriginalFilePath)}");
            line("");
            line(EscapeForBlockComment(rawCodeBehind.FullText));
            line("    */");
        }
    }

    /// <summary>
    /// The generated method is deliberately never declared `async`, even when the original was:
    /// its body is a single non-awaiting call, and an `async void` method with no `await`
    /// compiles with a CS1998 warning. The original modifier is recorded in the TODO comment
    /// instead, so a developer restoring the body knows to add `async` back.
    /// </summary>
    /// <remarks>
    /// The body reports through <c>MigrationTodo.NotMigrated</c> rather than throwing. Avalonia
    /// invokes these from the framework - including during XAML initialization, where a
    /// TabControl selecting its first tab raises SelectionChanged and a Window raises Loaded -
    /// so a throwing stub killed the generated app before its first window appeared. See
    /// AvaloniaProjectScaffolder.BuildMigrationTodo, including the switch that restores
    /// throwing.
    /// </remarks>
    private static void EmitHandler(Action<string> line, CodeBehindHandlerPlan handler, bool forwarded = false)
    {
        var rewrite = handler.Rewrite;
        var asyncModifier = rewrite?.RequiresAsync == true ? "async " : "";
        var accessibility = forwarded ? "internal" : "private";

        line($"    {accessibility} {asyncModifier}void {handler.MethodName}(object? sender, {handler.EventArgsTypeName} e)");
        line("    {");

        // The AXAML attribute is wired before the properties it reacts to are set, so this runs
        // once inside InitializeComponent - before any x:Name field exists. In WinForms the
        // designer had assigned every control field before anything could raise, so the faithful
        // answer is to do nothing.
        if (handler.NeedsInitializationGuard)
        {
            line($"        if (!{InitializationGuardFieldName})");
            line("        {");
            line("            return;");
            line("        }");
            line("");
        }

        foreach (var statement in rewrite?.MigratedStatements ?? [])
        {
            // Indent every line, not just the first: a translated `if` spans several.
            line(Indent(statement, "        "));
        }

        var remaining = handler.RemainingBody;

        // A whole-body rewrite whose tail did not translate puts the remainder in a local
        // function instead of appending it, because its structure calls that tail from two paths
        // and a remainder appended to the end would only ever be on one of them.
        if (remaining.Length > 0 && rewrite?.Remainder is { } placement)
        {
            line("");
            line($"        void {placement.LocalFunctionName}()");
            line("        {");
            foreach (var statement in placement.MigratedStatements)
            {
                line(Indent(statement, "            "));
            }

            if (placement.MigratedStatements.Count > 0)
            {
                line("");
            }

            line($"            /* REMAINING WINFORMS BODY of '{handler.OriginalMethodName}' - TODO(Winforms2Avalonia): migrate it into this method.");
            line(Indent(EscapeForBlockComment(remaining), "            "));
            line("            */");
            line($"            MigrationTodo.NotMigrated(nameof({handler.MethodName}), \"{handler.OriginalMethodName}\");");
            line("        }");
            line("    }");
            return;
        }

        if (remaining.Length > 0)
        {
            if (rewrite?.MigratedStatementCount > 0)
            {
                line("");
            }

            var originalSignature = handler.IsAsync ? $"async '{handler.OriginalMethodName}'" : $"'{handler.OriginalMethodName}'";
            var what = rewrite?.MigratedStatementCount > 0 ? "REMAINING WINFORMS BODY" : "ORIGINAL WINFORMS BODY";
            line($"        /* {what} of {originalSignature} - TODO(Winforms2Avalonia): migrate it into this method.");
            line(Indent(EscapeForBlockComment(remaining), "        "));
            line("        */");
            line($"        MigrationTodo.NotMigrated(nameof({handler.MethodName}), \"{handler.OriginalMethodName}\");");
        }
        else if (rewrite?.MigratedStatementCount is null or 0)
        {
            // An empty original body: nothing to migrate, but the subscription still needs a method.
            line($"        MigrationTodo.NotMigrated(nameof({handler.MethodName}), \"{handler.OriginalMethodName}\");");
        }

        line("    }");
    }

    /// <summary>
    /// The Avalonia replacement for a WinForms file dialog's <c>ShowDialog()</c>. It lives on the
    /// View because <c>StorageProvider</c> hangs off the TopLevel - and the View is the TopLevel,
    /// so `this` is all it needs. The designer never records which button opened which dialog
    /// (handler bodies aren't part of InitializeComponent), so this is emitted as a callable
    /// method rather than wired to any particular control.
    /// </summary>
    private static void EmitFileDialogMethod(Action<string> line, FileDialogPlan dialog, ViewRootKind root)
    {
        // ...which the View only *is* when it is the Window. Rooted at a UserControl (the browser
        // head's main view) the TopLevel has to be walked up to.
        var storageProvider = root == ViewRootKind.Window
            ? "StorageProvider"
            : "TopLevel.GetTopLevel(this)!.StorageProvider";

        line($"    /// <summary>Avalonia replacement for the WinForms '{dialog.FieldName}.ShowDialog()' call. Call this from the handler that used to open it.</summary>");
        line($"    private async Task {dialog.MethodName}()");
        line("    {");
        line($"        var result = await {storageProvider}.{dialog.PickerMethodName}({dialog.OptionsExpression(storageProvider)});");
        line($"        throw new NotImplementedException(\"TODO(Winforms2Avalonia): migrate the logic that used to run after '{dialog.FieldName}.ShowDialog()' here, using 'result'.\");");
        line("    }");
    }

    /// <summary>
    /// Avalonia EventArgs types that live outside the four namespaces every generated View
    /// already imports (Avalonia.Controls/Input/Interactivity and System). Only the ones a
    /// handler in this plan actually uses are imported, so no View gets an unused using.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> EventArgsNamespaces =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RangeBaseValueChangedEventArgs"] = "Avalonia.Controls.Primitives",
            ["ScrollEventArgs"] = "Avalonia.Controls.Primitives",
        };

    /// <summary>
    /// The namespaces a plan's component fields need: the component types themselves, plus the
    /// .NET args types their events carry - which are not Avalonia types, so nothing else brings
    /// them in.
    /// </summary>
    private static IEnumerable<string> ComponentNamespaces(FormMigrationPlan plan) =>
        plan.Components
            .Where(c => c.Namespace.Length > 0)
            .SelectMany(c => new[] { c.Namespace }.Concat(
                c.Subscriptions
                    .Select(s => ComponentFieldCatalog.TryGetEvent(c.ClrTypeName, s.EventName, out var e) ? e.ArgsNamespace : null)
                    .OfType<string>()))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal);

    private static IEnumerable<string> ExtraEventArgsNamespaces(FormMigrationPlan plan) =>
        plan.CodeBehindHandlers
            .Select(h => h.EventArgsTypeName)
            .Where(EventArgsNamespaces.ContainsKey)
            .Select(t => EventArgsNamespaces[t])
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal);

    /// <summary>
    /// A Windows-only component, built the first time something asks for it.
    /// </summary>
    /// <remarks>
    /// The laziness is the whole point, and it is a correctness fix rather than an optimisation.
    /// These types throw <c>PlatformNotSupportedException</c> off Windows - <c>EventLog</c> from
    /// its constructor - and the View's constructor runs during
    /// <c>OnFrameworkInitializationCompleted</c>, before the first window exists. Built eagerly,
    /// one Windows-only component made the whole converted app unlaunchable on Linux and macOS;
    /// built here, it fails at the point the original code actually used it, which is what the
    /// conversion report promises. Same reasoning as <c>MigrationTodo</c> not throwing.
    /// </remarks>
    private static void EmitLazyComponent(Action<string> line, ComponentFieldPlan component)
    {
        var field = $"_{component.FieldName}";

        line($"    private {component.ClrTypeName} {component.FieldName}");
        line("    {");
        line("        get");
        line("        {");
        line($"            if ({field} is null)");
        line("            {");

        if (component.Initializers.Count == 0)
        {
            line($"                {field} = new {component.ClrTypeName}();");
        }
        else
        {
            line($"                {field} = new {component.ClrTypeName}");
            line("                {");
            foreach (var initializer in component.Initializers)
            {
                line($"                    {initializer},");
            }

            line("                };");
        }

        foreach (var (eventName, handlerMethodName) in component.Subscriptions)
        {
            line($"                {field}.{eventName} += {handlerMethodName};");
        }

        line("            }");
        line("");
        line($"            return {field};");
        line("        }");
        line("    }");
    }

    /// <summary>
    /// A helper method whose whole body translated. Unlike a handler this carries no
    /// <c>MigrationTodo</c> and no comment: a helper is emitted as code only when there is
    /// nothing left over, so there is nothing to report.
    /// </summary>
    /// <summary>
    /// A property of the original Form or UserControl, carried over as real code.
    /// </summary>
    /// <remarks>
    /// Emitted with block accessors whatever the original used, since a translated body is a list
    /// of statements by the time it gets here - the shape it was written in is not information
    /// this converter kept, and re-deriving an expression body would only be cosmetic.
    /// </remarks>
    private static void EmitPromotedProperty(Action<string> line, PromotedPropertyPlan property)
    {
        var modifiers = property.ModifiersText.Length > 0 ? property.ModifiersText + " " : "";

        line($"    {modifiers}{property.TypeText} {property.Name}");
        line("    {");

        EmitAccessor("get", property.Getter);
        if (property.Getter is not null && property.Setter is not null)
        {
            line("");
        }

        EmitAccessor("set", property.Setter);
        line("    }");

        void EmitAccessor(string keyword, RewrittenBody? body)
        {
            if (body is null)
            {
                return;
            }

            line($"        {keyword}");
            line("        {");
            foreach (var statement in body.MigratedStatements)
            {
                line(Indent(statement, "            "));
            }

            line("        }");
        }
    }

    private static void EmitPromotedHelper(Action<string> line, PromotedHelperPlan helper)
    {
        var asyncModifier = helper.IsAsync ? "async " : "";

        // A helper that turned async returns `Task`, never `async void`: its callers await it,
        // and `void` is not awaitable. The planner only promotes void helpers into this shape.
        var returnType = helper.IsAsync ? "Task" : helper.ReturnTypeText;

        line($"    private {asyncModifier}{returnType} {helper.Name}{helper.ParameterListText}");
        line("    {");

        foreach (var statement in helper.Rewrite.MigratedStatements)
        {
            line(Indent(statement, "        "));
        }

        line("    }");
    }

    private static string Indent(string text, string indent) => EmittedText.Indent(text, indent);

    private static string EscapeForBlockComment(string text) => EmittedText.EscapeForBlockComment(text);

    private static bool UsesSemanticPassThrough(FormMigrationPlan plan) =>
        plan.PromotedFields.Any(f => f.IsSemantic)
        || plan.PromotedHelpers.Any(h => h.Rewrite.UsesSemanticPassThrough)
        || plan.ConstructorRewrite?.UsesSemanticPassThrough == true
        || plan.CodeBehindHandlers.Any(h => h.Rewrite?.UsesSemanticPassThrough == true);

    /// <summary>
    /// A field with no initializer whose type may be a non-nullable reference type - which the
    /// generated project's nullable context reports (CS8618) unless it starts as <c>default!</c>.
    /// The original assigned it in code that may not have come across. Syntax cannot tell a struct
    /// from a class, so only the types known to be values are spared; on any other struct
    /// <c>default!</c> is still exactly the default.
    /// </summary>
    private static bool NeedsNullForgivingDefault(PromotedFieldPlan field) =>
        !field.ModifiersText.Split(' ').Contains("const")
        && !field.TypeText.EndsWith('?')
        && !KnownValueTypes.Contains(field.TypeText);

    private static readonly HashSet<string> KnownValueTypes = new(StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong", "nint", "nuint",
        "float", "double", "decimal", "char",
        "DateTime", "DateTimeOffset", "TimeSpan", "DateOnly", "TimeOnly", "Guid",
    };
}
