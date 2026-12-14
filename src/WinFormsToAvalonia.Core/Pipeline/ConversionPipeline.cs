using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using WinFormsToAvalonia.Core.Emission;
using WinFormsToAvalonia.Core.Mapping;
using WinFormsToAvalonia.Core.Mapping.Vendors;
using WinFormsToAvalonia.Core.Model;
using WinFormsToAvalonia.Core.Parsing;
using WinFormsToAvalonia.Core.Scaffolding;
using WinFormsToAvalonia.Core.Semantics;
using WinFormsToAvalonia.FallbackControls;

namespace WinFormsToAvalonia.Core.Pipeline;

/// <summary>
/// Orchestrates the conversion stages: load the WinForms project, discover Forms, walk each
/// one's Designer.cs into a control tree, map controls to their Avalonia equivalents, emit
/// AXAML/ViewModel/code-behind, resolve any bundled fallback controls that were used, and
/// scaffold the resulting Avalonia project. Forms become Avalonia Windows and UserControls
/// Avalonia UserControls; Components are reported but have nothing to render - see
/// docs/known-limitations.md.
/// </summary>
public sealed class ConversionPipeline
{
    private readonly WinFormsProjectLoader _projectLoader = new();
    private readonly DesignerFileLocator _designerFileLocator = new();
    private readonly StartupFormLocator _startupFormLocator = new();
    private readonly DesignerSyntaxWalker _designerSyntaxWalker = new();
    private readonly ControlGraphBuilder _controlGraphBuilder = new();
    private readonly ResxReader _resxReader = new();

    private readonly CodeBehindExtractor _codeBehindExtractor = new();
    private readonly CodeBehindAnalyzer _codeBehindAnalyzer = new();
    private readonly AvaloniaProjectScaffolder _scaffolder = new();
    private readonly FallbackControlResolver _fallbackControlResolver = new();
    private readonly ConversionLog _log;

    /// <param name="log">Told what each stage is doing as it does it; nothing when null.</param>
    public ConversionPipeline(ConversionLog? log = null)
    {
        _log = log ?? ConversionLog.None;
    }

    /// <param name="solutionContext">
    /// What the rest of the solution contributes, when this project is one of several being
    /// converted together. Null - the default - is the ordinary single-project run.
    /// </param>
    /// <param name="cancellationToken">
    /// Checked between artifacts and inside a NuGet download, and never once writing has begun: a
    /// half-written output without its manifest would make the next run treat every file as edited.
    /// </param>
    public ConversionRunResult Run(
        ConversionOptions options, SolutionConversionContext? solutionContext = null, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var projectName = NamingConventions.DeriveProjectName(options.OutputDirectory);
        var viewModelEmitter = new ViewModelEmitter();
        var codeBehindEmitter = new ViewCodeBehindEmitter();
        // Every source file read and parsed once, whichever stage asks first.
        var sources = new SourceCache();

        _log.Stage($"Loading {Path.GetFileName(options.SourceProjectPath)}");
        var project = _projectLoader.Load(options.SourceProjectPath);
        _log.Detail(
            $"{(project.IsLegacyStyle ? "Legacy" : "SDK-style")} project{(project.IsLibrary ? " (class library)" : "")}, "
            + $"{string.Join(";", project.TargetFrameworks)}: {project.CompileFiles.Count} source file(s), "
            + $"{project.ResourceFiles.Count} .resx, {project.Packages.Count} NuGet package(s), "
            + $"{project.ProjectReferences.Count} project reference(s)");
        // The user's --mappings file: third-party base classes (a vendor's Form) decide what is
        // converted at all, so it is read before discovery; third-party controls are re-typed as a
        // WinForms control while parsing, or emitted as an element the user named.
        var userMappings = options.MappingsFile is { } mappingsFile
            ? UserMappings.Load(mappingsFile, new ControlMappingRegistry())
            : new Dictionary<string, UserMapping>(StringComparer.Ordinal);
        if (options.MappingsFile is not null)
        {
            _log.Detail($"Mappings file {options.MappingsFile}: {userMappings.Count} type(s)");
        }

        _log.Stage("Discovering Forms, UserControls and Components");
        // DevExpress and Telerik, minus anything the user mapped themselves - their entry wins.
        var vendors = VendorCatalog.BuiltIn.Without(userMappings.Keys);
        var allPairings = _designerFileLocator.Locate(project, vendors.ExternalBaseTypes(userMappings), sources);
        LogDiscovery(project.ProjectDirectory, allPairings);

        if (!allPairings.Any(p => p.Kind is WinFormsArtifactKind.Form or WinFormsArtifactKind.UserControl or WinFormsArtifactKind.Component))
        {
            throw new NoConvertibleArtifactsException(
                project.ProjectFilePath,
                [.. allPairings.SelectMany(p => p.UnresolvedBaseTypes).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
        }

        // UserControls first: a Form that hosts one must already have its mapping (and its
        // View's xmlns prefix) available by the time the Form is emitted.
        var pairings = allPairings
            .Where(p => p.Kind is WinFormsArtifactKind.UserControl && p.DesignerFilePath is not null)
            .Concat(allPairings.Where(p => p.Kind is WinFormsArtifactKind.Form && p.DesignerFilePath is not null))
            .ToList();

        var allWarnings = new List<string>();

        // The project compiled against the base class library alone. What binds there without
        // WinForms is provably the same code in the generated project - its plain source files
        // come across whole, and a handler statement that touches no control translates verbatim.
        _log.Stage("Compiling the project without WinForms (what can come across unchanged)");
        var semantics = SemanticProjectContext.Build(
            project,
            projectName,
            // Discovery lists every class; only the ones it converts (or saw a designer for) are
            // never copied. A plain class it classified as Other is exactly what may come across.
            allPairings
                .Where(p => p.Kind is not WinFormsArtifactKind.Other || p.DesignerFilePath is not null)
                .Select(p => p.FullyQualifiedName)
                .ToHashSet(StringComparer.Ordinal),
            NuGetPackageStore.Default(allowDownload: !options.Offline, _log, cancellationToken),
            sources);
        LogSemantics(semantics);

        // The main window is the Form `Application.Run` starts, not whichever Form discovery
        // happened to list first. Decided once, here, because two places act on it: the
        // --with-web split below and the App.axaml.cs the scaffolder writes.
        var startup = _startupFormLocator.Locate(
            project, pairings.Where(p => p.Kind == WinFormsArtifactKind.Form).ToList(), sources);
        // A class library has no Application.Run to find - saying so would be noise.
        if (startup.Warning is { } startupWarning && !project.IsLibrary)
        {
            allWarnings.Add(startupWarning);
        }

        var startupPairing = startup.Form
            ?? pairings.FirstOrDefault(p => p.Kind == WinFormsArtifactKind.Form);
        if (!project.IsLibrary)
        {
            _log.Detail(startupPairing is null
                ? "Main window: none (no Form to start)"
                : $"Main window: {startupPairing.ClassName}{(startup.Form is null ? " (Application.Run not found - first Form)" : "")}");
        }

        // A Component this project defines is plain .NET when it names nothing that would not
        // survive - so its source comes across and it gets a real field, instead of the whole
        // artifact kind being dropped with guidance.
        var carriedComponents = CarryOverProjectComponents(allPairings, projectName, allWarnings, sources);
        var carriedComponentNamespaces = carriedComponents.ToDictionary(
            c => c.ClassName, c => c.TargetNamespace, StringComparer.Ordinal);
        var carriedComponentEvents = carriedComponents
            .SelectMany(c => c.Events.Select(e => (Key: (c.ClassName, e.Key), e.Value)))
            .ToDictionary(x => x.Key, x => x.Value);
        var eventMappingRegistry = new EventMappingRegistry(carriedComponentEvents);

        var userControlViews = BuildUserControlViews(
            project.ProjectDirectory, projectName, pairings,
            solutionContext?.ExternalUserControls ?? []);

        // Every Form resolved to its View up front, before any of them is emitted: a handler that
        // opens another Form has to name a type whose View may not have been converted yet, so
        // unlike the UserControl ordering trick this genuinely needs a separate discovery pass.
        var formViews = BuildFormViews(project.ProjectDirectory, projectName, pairings);
        var projectMappers = userControlViews
            .Select(v => (IControlMapper)new UserControlMapper(v.WinFormsTypeName, v.ElementName))
            .Concat(ProjectComponentMappers(allPairings, carriedComponentNamespaces.Keys.ToHashSet(StringComparer.Ordinal)))
            .ToList();
        var projectTypeNames = projectMappers.Select(m => m.WinFormsTypeName).ToHashSet(StringComparer.Ordinal);
        foreach (var shadowed in userMappings.Keys.Where(projectTypeNames.Contains).Order(StringComparer.Ordinal))
        {
            allWarnings.Add(
                $"The mappings file maps '{shadowed}', which this project declares itself - the project's own type is "
                + "converted, and the mapping is ignored.");
        }

        var mappingRegistry = new ControlMappingRegistry(DefaultControlMappers.All
            .Concat(projectMappers)
            .Concat(userMappings.Values
                .Where(m => m.Element is not null && !projectTypeNames.Contains(m.SourceType))
                .Select(UserMappings.ToMapper)));

        var axamlEmitter = new AxamlEmitter(mappingRegistry);
        var windowWrapperEmitter = new WindowWrapperEmitter();
        // The project-wide resource file: designer properties read it, handler bodies read its
        // strings, and the generated project gets a class of the same shape (ProjectResourcesEmitter).
        var projectResources = ProjectResourcesReader.Read(project);
        var projectResourceClass = ProjectResourcesEmitter.Emit(projectResources, projectName);
        // Properties/Settings.settings, the same way: a same-shaped class, which bodies may use.
        var projectSettings = ProjectSettingsReader.Read(project);
        var projectSettingsClass = ProjectSettingsEmitter.Emit(projectSettings, projectName);
        var migrationPlanner = new FormMigrationPlanner(mappingRegistry, eventMappingRegistry)
        {
            ProjectStrings = projectResourceClass.Strings,
            ProjectSettings = projectSettingsClass.Access,
        };

        // Under --with-web the startup Form's View is rooted at a UserControl so the browser head
        // can show it under a single-view lifetime, and a generated Window hosts it on the desktop
        // head - the same Form the scaffolder is told to make the main window.
        // A library has no head to split into: its Views go wherever the referencing app runs.
        var withWeb = options.WithWeb && !project.IsLibrary;
        if (options.WithWeb && project.IsLibrary)
        {
            allWarnings.Add(
                $"{Path.GetFileName(project.ProjectFilePath)} is a class library, so --with-web was not applied to it: "
                + "it has no window of its own to split into desktop and browser heads. Its Views can still be used "
                + "from a browser head of the application that references it.");
        }

        var splitMainFormClassName = withWeb ? startupPairing?.ClassName : null;
        ConvertedFormOutput? startupOutput = null;

        var convertedForms = new List<ConvertedFormOutput>();
        var migrationSummaries = new List<ArtifactMigrationSummary>();
        var allUsedFallbackKeys = new HashSet<string>(StringComparer.Ordinal);
        var allRequiredNuGetPackages = new HashSet<string>(StringComparer.Ordinal);

        // The project's own subclasses of WinForms controls (`MyButton : Button`). A custom control
        // with a designer half of its own is one of these too - not a Form whose base is missing.
        var customControls = CustomControlBaseTypes(allPairings, vendors, userMappings);

        allWarnings.AddRange(UnresolvedBaseTypeWarnings(allPairings, customControls));

        var notifyIcons = new List<NotifyIconInfo>();
        var assetsToCopy = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (assetPath, content) in projectResourceClass.Assets)
        {
            assetsToCopy[assetPath] = content;
        }
        var tally = new ConversionTally();
        var mappableTypeNames = mappingRegistry.Mappers.Keys.ToHashSet(StringComparer.Ordinal);

        // Every artifact parsed before any of them is planned. A handler that says
        // `dialog.EnteredText` names a property of a View that may not be planned yet, so - like
        // BuildFormViews for the Forms themselves - ordering alone cannot settle it.
        _log.Stage($"Parsing {pairings.Count} designer file(s)");
        var parsedArtifacts = pairings
            .Select(p =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                _log.Trace($"Walking InitializeComponent of {p.ClassName}");
                var parsed = ParseArtifact(project.ProjectDirectory, p, allPairings, customControls, userMappings, vendors, sources);
                _log.Detail(
                    $"{p.ClassName}: {parsed.FormModel.Controls.Count} control(s), {parsed.FormModel.Components.Count} "
                    + $"component(s), {parsed.CodeBehind.HandlerMethods.Count} event handler(s)");
                return parsed;
            })
            .ToList();

        // Same pre-pass, same reason: a handler body may name a type declared inside a Form, and
        // the ViewModel collection a BindingSource becomes needs its element type while the Form
        // is being *planned*. Only the file writing waits (see below) - hoisting that too would
        // reorder MIGRATION.md's warnings for every project that carries no model type at all.
        var modelTypes = CarryOverModelTypes(pairings, projectName, semantics, sources);
        var synthesizedModelTypes = new Dictionary<string, string>(StringComparer.Ordinal);

        // By the full name: two Forms may share a simple name in different namespaces (one sample
        // per folder, each a `MainForm`), and keying by it crashed the whole conversion.
        var promotedPropertiesByArtifact = parsedArtifacts.ToDictionary(
            a => a.Pairing.FullyQualifiedName,
            a => migrationPlanner.PlanProperties(a.FormModel, a.CodeBehind, a.Pairing.Kind),
            StringComparer.Ordinal);

        // Only the public ones cross an artifact boundary - a private property is nobody else's
        // vocabulary, exactly as in C#. Looked up by the simple name a handler writes, so an
        // ambiguous one is left out: which of two MainForms `dialog.X` means is not decidable
        // from syntax, and the handler stays un-migrated rather than guessing.
        var viewPropertiesByType = parsedArtifacts
            .GroupBy(a => a.Pairing.ClassName, StringComparer.Ordinal)
            .Where(g => g.Count() == 1)
            .Select(g => g.Single())
            .ToDictionary(
                a => a.Pairing.ClassName,
                a => (IReadOnlyList<ViewPropertyInfo>)
                [
                    .. promotedPropertiesByArtifact[a.Pairing.FullyQualifiedName]
                        .Where(p => p.ModifiersText.Split(' ').Contains("public"))
                        .Select(p => new ViewPropertyInfo(p.Name, p.TypeText, p.Setter is not null)),
                ],
                StringComparer.Ordinal);

        foreach (var (pairing, relativeFolder, formModel, codeBehindModel, resx, walkWarnings) in parsedArtifacts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _log.Stage($"Converting {pairing.ClassName} ({pairing.Kind})");

            // What parsing looked at carries nothing into the output; from here on a lookup means
            // some stage of the conversion asked about the property.
            formModel.FormProperties.ResetReads();
            foreach (var control in formModel.Controls.Values)
            {
                control.Properties.ResetReads();
            }

            allWarnings.AddRange(walkWarnings);
            ResolveResourceAssets(formModel, resx, assetsToCopy, allWarnings);
            ResolveProjectResources(formModel, projectResources, projectResourceClass, allWarnings);
            ResolveProjectSettings(formModel, projectSettings, allWarnings);

            TallyComponents(formModel, mappingRegistry, tally, allWarnings,
                component => notifyIcons.Add(BuildNotifyIconInfo(
                    component, formModel, project.ProjectDirectory, assetsToCopy, allWarnings)));

            var viewClassName = NamingConventions.DeriveViewName(pairing.ClassName);
            var viewModelClassName = NamingConventions.DeriveViewModelName(pairing.ClassName);
            var rootKind = withWeb && ReferenceEquals(pairing, startupPairing)
                ? ViewRootKind.UserControl
                : (ViewRootKind?)null;

            // One plan per Form, shared by all three emitters, so they can never disagree about
            // where a handler ended up or which properties are bound.
            var migrationPlan = migrationPlanner.Plan(
                formModel, codeBehindModel, FormViewsVisibleFrom(formViews, pairing), pairing.Kind, carriedComponentNamespaces,
                new ViewSurfaceContext(promotedPropertiesByArtifact[pairing.FullyQualifiedName], viewPropertiesByType),
                // Collected just above, in this same iteration: only an icon whose file resolved
                // reaches App.axaml, and only those get an accessor a handler could name.
                notifyIcons.Where(i => i.IsLive)
                    .Select(i => i.FieldName)
                    .ToHashSet(StringComparer.Ordinal),
                rootKind,
                modelTypes.Context,
                semantics.ForClass(pairing.FullyQualifiedName));
            allWarnings.AddRange(migrationPlan.Warnings);
            tally.CodeBehindNotes.AddRange(migrationPlan.CodeBehindNotes);
            LogPlan(pairing.ClassName, migrationPlan);

            // Synthesized rather than lifted, so it comes from the plan rather than from the
            // pre-pass that carried the Form's own nested types over.
            foreach (var checkedList in migrationPlan.CheckedLists)
            {
                synthesizedModelTypes[$"Models/{checkedList.ElementTypeName}.cs"] =
                    CheckedListItemEmitter.EmitItemType(checkedList);
            }

            // Unlike every other fallback key, these come from a translated *handler body*
            // (MessageBoxFallback) rather than from an element in the AXAML, so they have to be
            // unioned in here - AxamlEmissionResult never sees them.
            allUsedFallbackKeys.UnionWith(migrationPlan.RequiredFallbackKeys);

            // Non-visual components emitted as real fields can need a package of their own, the
            // same double-allowlist path a mapper's RequiredNuGetPackage takes.
            allRequiredNuGetPackages.UnionWith(migrationPlan.RequiredNuGetPackages);
            var (migratedStatements, totalStatements) = migrationPlan.StatementMigration;
            tally.MigratedStatements += migratedStatements;
            tally.HandlerStatements += totalStatements;
            tally.MigrationBlockers.AddRange(migrationPlan.HandlerRemainders
                .Select(remainder => MigrationBlockerClassifier.Classify(remainder, formModel.Controls, mappableTypeNames))
                .OfType<string>());

            var axamlResult = axamlEmitter.EmitView(
                formModel, projectName, viewClassName, viewModelClassName, migrationPlan, relativeFolder,
                emitFallbackControls: !options.NoFallbackControls, pairing.Kind, userControlViews, rootKind);
            allUsedFallbackKeys.UnionWith(axamlResult.UsedFallbackKeys);
            allRequiredNuGetPackages.UnionWith(axamlResult.RequiredNuGetPackages);
            allWarnings.AddRange(axamlResult.Warnings);
            tally.Direct += axamlResult.DirectControlCount;
            tally.Fallback += axamlResult.FallbackControlCount;
            tally.Unsupported += axamlResult.UnsupportedControlCount;
            tally.ConvertedElsewhere += axamlResult.ConvertedElsewhereCount;
            tally.ConvertedElsewhereNotes.AddRange(axamlResult.ConvertedElsewhereNotes);
            _log.Detail(
                $"{viewClassName}.axaml: {axamlResult.DirectControlCount} direct, {axamlResult.FallbackControlCount} via fallback "
                + $"control, {axamlResult.UnsupportedControlCount} without an element, {axamlResult.ConvertedElsewhereCount} "
                + "converted elsewhere");
            foreach (var group in formModel.Controls.Values
                .GroupBy(c => c.ClrTypeName, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                _log.Trace(
                    $"{group.Key} x{group.Count()}: {string.Join(", ", group.Select(c => c.FieldName).Order(StringComparer.Ordinal))}"
                    + (mappingRegistry.Mappers.ContainsKey(group.Key) ? "" : " (no mapping)"));
            }

            var viewModel = viewModelEmitter.EmitViewModel(migrationPlan, projectName, relativeFolder, viewModelClassName);
            var rawCodeBehind = options.SkipCodeBehindComments ? null : _codeBehindExtractor.Extract(pairing.PrimaryFilePath, sources);
            var viewCodeBehind = codeBehindEmitter.EmitViewCodeBehind(
                projectName, relativeFolder, viewClassName, viewModelClassName, migrationPlan, rawCodeBehind,
                pairing.Kind, rootKind);

            var windowWrapper = rootKind == ViewRootKind.UserControl
                ? BuildWindowWrapper(
                    windowWrapperEmitter, formModel, migrationPlan, projectName, relativeFolder,
                    pairing.ClassName, viewClassName, axamlResult.DeferredWindowEvents ?? [])
                : null;

            var output = new ConvertedFormOutput(
                relativeFolder, viewClassName, viewModelClassName, axamlResult.Axaml, viewCodeBehind, viewModel,
                pairing.Kind, windowWrapper);
            convertedForms.Add(output);
            if (ReferenceEquals(pairing, startupPairing))
            {
                startupOutput = output;
            }

            migrationSummaries.Add(SummarizeMigration(
                pairing.ClassName, relativeFolder, viewClassName, viewModelClassName, migrationPlan));

            // Last, once every emitter has had its chance to ask.
            if (DesignerPropertyCoverage.Report(
                    pairing.ClassName, pairing.Kind, formModel, c => mappingRegistry.Mappers.ContainsKey(c.ClrTypeName))
                is { } untranslated)
            {
                allWarnings.Add(untranslated);
            }
        }

        // A bundled template can need a package of its own (ColorDialogFallback wraps Avalonia's
        // separately-shipped ColorView). Unioned here rather than in the loop because the full set
        // of used templates is only known once every form has been emitted - and the csproj is
        // written by the very next call.
        foreach (var key in allUsedFallbackKeys)
        {
            if (FallbackControlCatalog.All.TryGetValue(key, out var template)
                && template.RequiredNuGetPackage is { } package)
            {
                allRequiredNuGetPackages.Add(package);
            }
        }

        if (project.IsLibrary)
        {
            allWarnings.AddRange(LibraryWarnings(project, allRequiredNuGetPackages, notifyIcons));
        }

        _log.Stage("Scaffolding the Avalonia project");
        if (allUsedFallbackKeys.Count > 0)
        {
            _log.Detail($"Bundled fallback controls: {string.Join(", ", allUsedFallbackKeys.Order(StringComparer.Ordinal))}");
        }

        if (allRequiredNuGetPackages.Count > 0)
        {
            _log.Detail($"Extra NuGet packages: {string.Join(", ", allRequiredNuGetPackages.Order(StringComparer.Ordinal))}");
        }

        var vfs = _scaffolder.BuildProject(
            projectName, convertedForms, allRequiredNuGetPackages, project.IsLibrary ? [] : notifyIcons,
            solutionContext?.ProjectReferences ?? [], project.IsLibrary ? null : startupOutput,
            asLibrary: project.IsLibrary,
            carriedPackages: semantics.CarriedPackages);
        _fallbackControlResolver.CopyResolvedTemplates(vfs, projectName, allUsedFallbackKeys);

        AddCarriedSource(vfs, carriedComponents, semantics, modelTypes, synthesizedModelTypes, allRequiredNuGetPackages, allWarnings);
        AddProjectResources(vfs, project, assetsToCopy, projectResourceClass, projectSettingsClass, allWarnings);

        // Before the checklist, so what a browser head cannot do is in the same list as everything
        // else this conversion left to a human.
        if (withWeb)
        {
            allWarnings.AddRange(WebHeadWarnings(allRequiredNuGetPackages, notifyIcons, splitMainFormClassName));
        }

        // The map to the work this conversion deliberately left for a human. Written through the
        // VFS like everything else, so --dry-run and the preserve-existing re-run behave on it.
        vfs.AddText("MIGRATION.md", new MigrationChecklistEmitter().Emit(
            projectName, options.SourceProjectPath, tally.MigratedStatements, tally.HandlerStatements,
            allWarnings, migrationSummaries, tally.ConvertedElsewhereNotes, tally.CodeBehindNotes));

        // Last, so every stage above - and the fallback templates, components, assets and
        // MIGRATION.md added since the scaffold - keeps writing single-project relative paths.
        if (withWeb)
        {
            _log.Stage("Splitting into a shared library, a desktop and a browser head");
            vfs = _scaffolder.SplitIntoHeads(
                vfs, projectName, allRequiredNuGetPackages, solutionContext?.ProjectReferences ?? [], semantics.CarriedPackages);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var writeResult = WriteOutput(vfs, options, allWarnings);
        var preservedFiles = writeResult?.Preserved.ToList() ?? [];

        stopwatch.Stop();
        _log.Detail(
            $"Done in {stopwatch.Elapsed.TotalSeconds:0.00}s: {tally.MigratedStatements}/{tally.HandlerStatements} handler "
            + $"statement(s) migrated, {allWarnings.Count} warning(s)");

        var report = new ConversionReport(
            project.IsLegacyStyle,
            project.TargetFrameworks,
            convertedForms.Count(f => f.Kind == WinFormsArtifactKind.Form),
            convertedForms.Count(f => f.Kind == WinFormsArtifactKind.UserControl),
            tally.Direct,
            tally.Fallback,
            tally.Unsupported,
            allUsedFallbackKeys.OrderBy(k => k, StringComparer.Ordinal).ToList(),
            allRequiredNuGetPackages.OrderBy(p => p, StringComparer.Ordinal).ToList(),
            allWarnings,
            stopwatch.Elapsed,
            preservedFiles,
            tally.MigratedStatements,
            tally.HandlerStatements,
            tally.ConvertedElsewhere,
            tally.ConvertedElsewhereNotes,
            tally.CodeBehindNotes,
            writeResult?.Pruned,
            writeResult?.Orphaned,
            MigrationBlockerClassifier.Histogram(tally.MigrationBlockers));

        return new ConversionRunResult(vfs, report);
    }

    /// <summary>What a run counts as it goes - every number and list the report and MIGRATION.md are built from.</summary>
    private sealed class ConversionTally
    {
        public int Direct { get; set; }
        public int Fallback { get; set; }
        public int Unsupported { get; set; }
        public int ConvertedElsewhere { get; set; }
        public List<string> ConvertedElsewhereNotes { get; } = [];
        public List<string> CodeBehindNotes { get; } = [];
        public int MigratedStatements { get; set; }
        public int HandlerStatements { get; set; }

        /// <summary>The first statement each unfinished handler stopped at, bucketed - see MigrationBlockerClassifier.</summary>
        public List<string> MigrationBlockers { get; } = [];
    }

    private void LogSemantics(SemanticProjectContext semantics)
    {
        _log.Detail(
            $"{semantics.CarriedFiles.Count} UI-neutral source file(s) carried over, "
            + $"{semantics.CarriedPackages.Count} NuGet package(s) carried, {semantics.NotCarriedPackages.Count} left behind");
        foreach (var carried in semantics.CarriedFiles)
        {
            _log.Trace($"Carried over: {carried.RelativePath}");
        }

        foreach (var package in semantics.CarriedPackages)
        {
            _log.Trace($"Carried package: {package.Id} {package.Version}");
        }

        foreach (var package in semantics.NotCarriedPackages)
        {
            _log.Trace($"Left behind: {package.Id} {package.Version} - {package.Reason}");
        }
    }

    /// <summary>
    /// A group with a .Designer.cs that still didn't classify is a designer artifact this run is
    /// about to skip - almost always a Form deriving from a base class in a referenced assembly,
    /// which syntax alone cannot follow. Said, rather than dropped.
    /// </summary>
    private static IEnumerable<string> UnresolvedBaseTypeWarnings(
        IReadOnlyList<DesignerFilePairing> allPairings, IReadOnlyDictionary<string, string> customControls) =>
        allPairings
            .Where(p => p.UnresolvedBaseTypes.Count > 0 && !customControls.ContainsKey(p.ClassName))
            .Select(skipped =>
                $"'{skipped.FullyQualifiedName}' has a designer file but derives from " +
                $"{string.Join("/", skipped.UnresolvedBaseTypes)}, which could not be traced to a WinForms " +
                "base type inside this project - it was not converted. If that base type is a Form or " +
                "UserControl from a referenced assembly, convert its project too - or, for a vendor's base class, " +
                $"say what it is in a --mappings file: {{ \"controls\": {{ \"{skipped.UnresolvedBaseTypes[0]}\": {{ \"as\": \"Form\" }} }} }}.");

    /// <summary>Counts each non-visual component of the Form into the run's tally.</summary>
    private static void TallyComponents(
        FormModel formModel,
        ControlMappingRegistry mappingRegistry,
        ConversionTally tally,
        List<string> allWarnings,
        Action<ControlModel> onNotifyIcon)
    {
        foreach (var component in formModel.Components)
        {
            var mappedComponent = mappingRegistry.Map(component);
            switch (mappedComponent.Status)
            {
                case MappingStatus.Fallback:
                    tally.Fallback++;
                    allWarnings.AddRange(mappedComponent.Warnings);
                    break;
                // "No element" covers two unrelated pieces of news. A Timer, a ToolTip, a
                // NotifyIcon and the dialogs are converted - just not as elements - and
                // saying so in the same red count as a type nothing handles is what made a
                // working conversion look like dozens of failures.
                case MappingStatus.Unsupported
                    when mappedComponent.Disposition == UnsupportedDisposition.FeatureElsewhere:
                    tally.ConvertedElsewhere++;
                    tally.ConvertedElsewhereNotes.AddRange(mappedComponent.Warnings);
                    break;
                case MappingStatus.Unsupported:
                    tally.Unsupported++;
                    allWarnings.AddRange(mappedComponent.Warnings);
                    break;
            }

            if (component.ClrTypeName == "NotifyIcon")
            {
                onNotifyIcon(component);
            }
        }
    }

    /// <summary>
    /// The source that comes across rather than being generated: the project's own components,
    /// its UI-neutral files and the model types lifted out of its Forms.
    /// </summary>
    private static void AddCarriedSource(
        VirtualFileSystem vfs,
        IReadOnlyList<CarriedOverComponent> carriedComponents,
        SemanticProjectContext semantics,
        CarriedModelTypes modelTypes,
        Dictionary<string, string> synthesizedModelTypes,
        HashSet<string> allRequiredNuGetPackages,
        List<string> allWarnings)
    {
        foreach (var (relativePath, text) in carriedComponents.SelectMany(c => c.Files))
        {
            vfs.AddText(relativePath, text);
        }

        // The project's own UI-neutral source - models, services, helpers - unchanged. Never over
        // a file the conversion generated itself.
        foreach (var carried in semantics.CarriedFiles)
        {
            if (vfs.TryGetText(carried.RelativePath, out _))
            {
                allWarnings.Add(
                    $"'{carried.RelativePath}' was not carried over: the conversion generates a file at that path itself.");
                continue;
            }

            vfs.AddText(carried.RelativePath, carried.Text);
        }

        // A package the conversion references itself - a component's, at the version it pins - is
        // not "left behind", whatever the semantic check thought of it.
        allWarnings.AddRange(semantics.NotCarriedPackages
            .Where(p => !allRequiredNuGetPackages.Contains(p.Id, StringComparer.OrdinalIgnoreCase))
            .Select(p => p.Message));
        allWarnings.AddRange(semantics.Warnings);

        allWarnings.AddRange(modelTypes.Warnings);

        foreach (var (relativePath, text) in modelTypes.Files)
        {
            vfs.AddText(relativePath, text);
        }

        foreach (var (relativePath, text) in synthesizedModelTypes.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            vfs.AddText(relativePath, text);
        }
    }

    /// <summary>Copied assets, and the generated Properties/Resources.cs and Settings.cs.</summary>
    private static void AddProjectResources(
        VirtualFileSystem vfs,
        WinFormsProjectModel project,
        Dictionary<string, byte[]> assetsToCopy,
        ProjectResourceClass projectResourceClass,
        ProjectSettingsClass projectSettingsClass,
        List<string> allWarnings)
    {
        foreach (var (assetPath, content) in assetsToCopy)
        {
            vfs.AddBinary(assetPath, content);
        }

        if (projectResourceClass.File is { } resourcesFile)
        {
            vfs.AddText(resourcesFile.RelativePath, resourcesFile.Text);
        }

        allWarnings.AddRange(projectResourceClass.Warnings);

        if (projectSettingsClass.File is { } settingsFile)
        {
            vfs.AddText(settingsFile.RelativePath, settingsFile.Text);
        }

        allWarnings.AddRange(projectSettingsClass.Warnings);

        if (projectResourceClass.File is not null && SatelliteResourcesWarning(project) is { } satelliteWarning)
        {
            allWarnings.Add(satelliteWarning);
        }
    }

    /// <summary>
    /// The one place this run's bytes reach the disk - nothing at all under <c>--dry-run</c>. A file
    /// that could not be written becomes a warning rather than ending the run.
    /// </summary>
    private WriteToDiskResult? WriteOutput(VirtualFileSystem vfs, ConversionOptions options, List<string> warnings)
    {
        if (options.DryRun)
        {
            _log.Detail($"Dry run: {vfs.RelativePaths.Count()} file(s) generated, none written");
            foreach (var path in vfs.RelativePaths)
            {
                _log.Trace($"Would write: {path}");
            }

            return null;
        }

        _log.Stage($"Writing {vfs.RelativePaths.Count()} file(s) to {options.OutputDirectory}");
        var result = vfs.WriteToDisk(
            options.OutputDirectory,
            options.OverwriteAll ? ExistingFileStrategy.Overwrite : ExistingFileStrategy.PreserveExisting,
            options.Prune);
        LogWrite(result);
        foreach (var (path, reason) in result.Failed)
        {
            warnings.Add($"'{path}' could not be written ({reason}) - close whatever holds it open and run again.");
        }

        return result;
    }

    /// <summary>
    /// Properties/Resources.hu.resx and friends. The carried class inlines the neutral strings, so a
    /// translated build would show only those - said once, with the cultures by name.
    /// </summary>
    private static string? SatelliteResourcesWarning(WinFormsProjectModel project)
    {
        var cultures = project.ResourceFiles
            .Where(f => string.Equals(Path.GetFileName(Path.GetDirectoryName(f)), "Properties", StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(f) is var name
                && name.StartsWith("Resources.", StringComparison.OrdinalIgnoreCase)
                && name.Split('.').Length == 3)
            .Select(f => Path.GetFileName(f).Split('.')[1])
            .Order(StringComparer.Ordinal)
            .ToList();

        return cultures.Count == 0
            ? null
            : $"Properties/Resources.resx has translations ({string.Join(", ", cultures)}) that the generated "
                + "Properties.Resources class does not carry - it holds the neutral strings only. Move them into Avalonia "
                + "resource dictionaries or a ResourceManager if the app must stay localized.";
    }

    private void LogDiscovery(string projectDirectory, IReadOnlyList<DesignerFilePairing> allPairings)
    {
        int Count(WinFormsArtifactKind kind) => allPairings.Count(p => p.Kind == kind);
        _log.Detail(
            $"{Count(WinFormsArtifactKind.Form)} Form(s), {Count(WinFormsArtifactKind.UserControl)} UserControl(s), "
            + $"{Count(WinFormsArtifactKind.Component)} Component(s), {Count(WinFormsArtifactKind.Other)} other class(es)");

        // An Other with no designer is every plain class in the project - not a decision worth a line.
        foreach (var pairing in allPairings.Where(p => p.Kind is not WinFormsArtifactKind.Other || p.DesignerFilePath is not null))
        {
            var file = pairing.DesignerFilePath ?? pairing.PrimaryFilePath;
            _log.Trace(
                $"{pairing.Kind} {pairing.FullyQualifiedName}"
                + (file is null ? "" : $" ({Path.GetRelativePath(projectDirectory, file)})")
                + (pairing.UnresolvedBaseTypes.Count > 0 ? $" - unresolved base {string.Join("/", pairing.UnresolvedBaseTypes)}" : ""));
        }
    }

    /// <summary>Where each handler landed, and for an unfinished one the statement it stopped at.</summary>
    private void LogPlan(string className, FormMigrationPlan plan)
    {
        var (migrated, total) = plan.StatementMigration;
        _log.Detail(
            $"{className}: {plan.CodeBehindHandlers.Count} handler(s) in code-behind, {plan.ViewModelCommands.Count} "
            + $"promoted to a [RelayCommand], {migrated}/{total} statement(s) migrated");

        foreach (var handler in plan.CodeBehindHandlers)
        {
            _log.Trace($"{className}.{handler.OriginalMethodName} -> code-behind {handler.MethodName}: "
                + Outcome(handler.IsUnfinished, handler.Rewrite, handler.RemainingBody));
        }

        foreach (var command in plan.ViewModelCommands)
        {
            _log.Trace($"{className}.{command.OriginalMethodName} -> [RelayCommand] {command.CommandMethodName}: "
                + Outcome(command.IsUnfinished, command.Rewrite, command.RemainingBody));
        }

        static string Outcome(bool unfinished, RewrittenBody? rewrite, string remaining)
        {
            var done = rewrite?.MigratedStatementCount ?? 0;
            return !unfinished ? $"migrated ({done} statement(s))"
                : done > 0 ? $"partly migrated ({done}/{rewrite!.TotalStatementCount}), stopped at: {FirstLineOf(remaining)}"
                : remaining.Length > 0 ? $"not migrated, stopped at: {FirstLineOf(remaining)}"
                : "empty body";
        }
    }

    private void LogWrite(WriteToDiskResult result)
    {
        _log.Detail(
            $"{result.Written.Count} written, {result.Unchanged.Count} unchanged, {result.Preserved.Count} preserved "
            + $"(edited - new version beside it as *.w2a-new), {result.Pruned.Count} pruned, {result.Orphaned.Count} orphaned");
        foreach (var (label, paths) in new[]
                 {
                     ("Written", result.Written), ("Unchanged", result.Unchanged), ("Preserved", result.Preserved),
                     ("Pruned", result.Pruned), ("Orphaned", result.Orphaned),
                 })
        {
            foreach (var path in paths)
            {
                _log.Trace($"{label}: {path}");
            }
        }
    }

    /// <summary>
    /// Turns every <see cref="PropertyValue.ResourceReference"/> the walker produced into a real
    /// file under the generated project's <c>Assets/</c>, rewriting the property to the asset
    /// path so the ordinary mapping/emission path can treat it as any other literal.
    /// </summary>
    /// <remarks>
    /// Runs over <see cref="FormModel.Controls"/> - the flat lookup - so nested controls and
    /// non-visual components are covered without walking the tree. A payload that cannot be
    /// decoded has its property removed rather than pointed at a file the conversion never
    /// wrote: Avalonia resolves an Image source at run time, so a dangling asset reference
    /// builds fine and then throws in front of the user.
    /// </remarks>
    private static void ResolveResourceAssets(
        FormModel formModel, ResxDocument resx, IDictionary<string, byte[]> assetsToCopy, List<string> warnings)
    {
        var imageListAssets = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        foreach (var control in formModel.Controls.Values)
        {
            foreach (var (propertyName, value) in control.Properties.ToList())
            {
                if (value is not PropertyValue.ResourceReference(var resourceKey))
                {
                    continue;
                }

                control.Properties.Remove(propertyName);

                var entry = resx.EntriesFor(OwnerOf(resourceKey)).FirstOrDefault(e => e.Name == resourceKey);
                if (entry is null || !entry.IsBinary)
                {
                    warnings.Add(
                        $"'{control.FieldName}.{propertyName}' reads resource '{resourceKey}', which was not found as a " +
                        "binary entry in the form's .resx - the property is not set in the generated view.");
                    continue;
                }

                // An ImageList is a whole strip of images in one payload rather than a single
                // file, so it takes the reader that knows that structure - and produces N assets.
                if (propertyName == "ImageStream")
                {
                    ResolveImageList(formModel, control, resourceKey, entry.Value, assetsToCopy, imageListAssets, warnings);
                    continue;
                }

                if (!ResxImageExtractor.TryExtract(entry.Value, out var image))
                {
                    warnings.Add(
                        $"'{control.FieldName}.{propertyName}': the .resx payload for '{resourceKey}' is not a " +
                        "recognizable image (PNG/JPEG/GIF/BMP/ICO) - export it from the original project by hand and " +
                        "reference it from Assets/.");
                    continue;
                }

                var assetPath = FormAssetPath(formModel, $"{control.FieldName}_{propertyName}{image.FileExtension}");
                assetsToCopy[assetPath] = image.Bytes;
                control.Properties[propertyName] = new PropertyValue.Literal($"/{assetPath}");
            }
        }

        ResolveImageListReferences(formModel, imageListAssets, warnings);

        // The Form's own - in practice its Icon, which every Form with a custom icon stores as
        // `$this.Icon`. A Window takes it as an asset path, like an Image.
        foreach (var (propertyName, value) in formModel.FormProperties.ToList())
        {
            if (value is not PropertyValue.ResourceReference(var resourceKey))
            {
                continue;
            }

            formModel.FormProperties.Remove(propertyName);
            var entry = resx.EntriesFor(OwnerOf(resourceKey)).FirstOrDefault(e => e.Name == resourceKey);
            if (entry is null || !entry.IsBinary || !ResxImageExtractor.TryExtract(entry.Value, out var image))
            {
                warnings.Add(
                    $"Form '{formModel.ClassName}': its {propertyName} reads resource '{resourceKey}', which is not a " +
                    "recognizable image in the form's .resx - the property is not set in the generated view.");
                continue;
            }

            var assetPath = FormAssetPath(formModel, $"{propertyName}{image.FileExtension}");
            assetsToCopy[assetPath] = image.Bytes;
            formModel.FormProperties[propertyName] = new PropertyValue.Literal($"/{assetPath}");
        }
    }

    /// <summary>
    /// Turns every <see cref="PropertyValue.ProjectResource"/> - a designer's
    /// <c>Properties.Resources.X</c> - into what it holds: the string itself, or an image copied
    /// to <c>Assets/Resources/</c> once however many controls use it.
    /// </summary>
    /// <remarks>
    /// The designer writes this shape whenever an image was picked from "Project resource file",
    /// which Visual Studio offers first. It used to be evaluated as an enum member named after the
    /// resource, so a PictureBox lost its image and a Label showed the resource's name.
    /// </remarks>
    private static void ResolveProjectResources(
        FormModel formModel, ProjectResources resources, ProjectResourceClass carried, List<string> warnings)
    {
        void ResolveIn(PropertyBag properties, string owner)
        {
            foreach (var (propertyName, value) in properties.ToList())
            {
                if (value is not PropertyValue.ProjectResource(var name))
                {
                    continue;
                }

                properties.Remove(propertyName);
                if (TryResolveProjectResource(resources, carried, name, out var resolved, out var problem))
                {
                    properties[propertyName] = resolved;
                }
                else
                {
                    warnings.Add($"'{owner}.{propertyName}' reads Properties.Resources.{name}, {problem} - the property is not set in the generated view.");
                }
            }
        }

        ResolveIn(formModel.FormProperties, formModel.ClassName);
        foreach (var control in formModel.Controls.Values)
        {
            ResolveIn(control.Properties, control.FieldName);
        }
    }

    /// <summary>
    /// What a converted class library cannot do for itself, because it is the referencing
    /// application's <c>App.axaml</c> that does it: theme a packaged control, host a tray icon.
    /// </summary>
    private static IEnumerable<string> LibraryWarnings(
        WinFormsProjectModel project, IReadOnlySet<string> packages, IReadOnlyList<NotifyIconInfo> notifyIcons)
    {
        yield return $"{Path.GetFileName(project.ProjectFilePath)} is a class library (OutputType Library), so it is "
            + "converted as one: no Program.cs, no App.axaml, no placeholder window - its Views are for the "
            + "applications that reference it.";

        foreach (var package in packages
                     .Where(AvaloniaProjectScaffolder.PackageStyleIncludes.ContainsKey)
                     .Order(StringComparer.Ordinal))
        {
            yield return $"This library's Views use {package}, whose controls render only when the application's "
                + $"App.axaml includes its theme: <StyleInclude Source=\"{AvaloniaProjectScaffolder.PackageStyleIncludes[package]}\" />. "
                + "Add it to every application that references this library (a converted one only has it if it uses the package itself).";
        }

        foreach (var icon in notifyIcons)
        {
            yield return $"NotifyIcon '{icon.FieldName}' is not converted: a tray icon lives in the application's App.axaml "
                + "(TrayIcon.Icons), and a library has none. Declare it in the referencing application.";
        }
    }

    /// <summary>
    /// Every <see cref="PropertyValue.ProjectSetting"/> - a designer's
    /// <c>Properties.Settings.Default.X</c> - as the setting's default value, and reported: the
    /// designer writes it beside an application-settings binding, so the original control followed
    /// the saved value, and the generated view shows only the default.
    /// </summary>
    private static void ResolveProjectSettings(FormModel formModel, ProjectSettings settings, List<string> warnings)
    {
        void ResolveIn(PropertyBag properties, string owner)
        {
            foreach (var (propertyName, value) in properties.ToList())
            {
                if (value is not PropertyValue.ProjectSetting(var name))
                {
                    continue;
                }

                properties.Remove(propertyName);
                var entry = settings.Entries.FirstOrDefault(e => e.Name == name);
                if (entry is not null && DefaultSettingValue(entry) is { } literal)
                {
                    properties[propertyName] = new PropertyValue.Literal(literal);
                    warnings.Add(
                        $"'{owner}.{propertyName}' is set from Properties.Settings.Default.{name}; the generated view shows "
                        + "its default value. Read the setting in the constructor (and write it back on change) if it should "
                        + "follow the saved one.");
                }
                else
                {
                    warnings.Add(
                        $"'{owner}.{propertyName}' is set from Properties.Settings.Default.{name}, which "
                        + (entry is null ? "Properties/Settings.settings does not declare" : $"is a {entry.TypeName} this converter cannot write")
                        + " - the property is not set in the generated view.");
                }
            }
        }

        ResolveIn(formModel.FormProperties, formModel.ClassName);
        foreach (var control in formModel.Controls.Values)
        {
            ResolveIn(control.Properties, control.FieldName);
        }
    }

    private static object? DefaultSettingValue(ProjectSettingEntry entry)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var text = entry.DefaultValue ?? "";
        return entry.TypeName switch
        {
            "System.String" => text,
            "System.Boolean" => bool.TryParse(text, out var b) ? b : null,
            "System.Int32" => int.TryParse(text, System.Globalization.NumberStyles.Integer, invariant, out var i) ? i : null,
            "System.Double" => double.TryParse(text, System.Globalization.NumberStyles.Float, invariant, out var d) ? d : null,
            "System.Decimal" => decimal.TryParse(text, System.Globalization.NumberStyles.Number, invariant, out var m) ? m : null,
            _ => null,
        };
    }

    /// <summary>One project resource as a property value: the string itself, or the copied image's path.</summary>
    private static bool TryResolveProjectResource(
        ProjectResources resources,
        ProjectResourceClass carried,
        string name,
        out PropertyValue value,
        out string problem)
    {
        value = null!;
        problem = "";
        if (!resources.TryGet(name, out var entry))
        {
            problem = resources.FilePath is null
                ? "but the project has no Properties/Resources.resx"
                : "which Properties/Resources.resx does not declare";
            return false;
        }

        if (entry is { Kind: ProjectResourceKind.Text, TypeSimpleName: "String", Text: { } text })
        {
            value = new PropertyValue.Literal(text);
            return true;
        }

        if (carried.AssetPaths.TryGetValue(entry.Name, out var assetPath))
        {
            value = new PropertyValue.Literal($"/{assetPath}");
            return true;
        }

        problem = entry.Kind == ProjectResourceKind.File && entry.FilePath is null && entry.TypeSimpleName != "String"
            ? "whose file reference does not exist on disk"
            : $"a {entry.TypeSimpleName ?? "binary"} resource this converter cannot carry over";
        return false;
    }

    /// <summary>
    /// The <c>Assets/</c> path of a file extracted from one Form's (or UserControl's) .resx.
    /// </summary>
    /// <remarks>
    /// Prefixed with the owning class because every designer names its controls from the same
    /// sequence - two Forms each with a <c>pictureBox1.Image</c> wrote one shared asset, and both
    /// Views showed whichever Form was converted last.
    /// </remarks>
    private static string FormAssetPath(FormModel formModel, string fileName) =>
        $"Assets/{formModel.ClassName}_{fileName}";

    /// <summary>
    /// Unpacks one <c>ImageList.ImageStream</c> into a numbered PNG per image under
    /// <c>Assets/</c>, and remembers the list so <see cref="ResolveImageListReferences"/> can
    /// turn an <c>ImageIndex</c> into one of those paths.
    /// </summary>
    /// <remarks>
    /// The images are written even when nothing ends up referencing them. They are the one thing
    /// in a WinForms project that a developer genuinely cannot get at by hand - the payload is a
    /// BinaryFormatter blob no modern .NET can open - so having them sitting in <c>Assets/</c>,
    /// named after the field and index the original code used, is worth more than the bytes cost.
    /// </remarks>
    private static void ResolveImageList(
        FormModel formModel,
        ControlModel control,
        string resourceKey,
        string base64,
        IDictionary<string, byte[]> assetsToCopy,
        IDictionary<string, IReadOnlyList<string>> imageListAssets,
        List<string> warnings)
    {
        if (ImageListExtractor.TryExtract(base64) is not { } imageList)
        {
            warnings.Add(
                $"ImageList '{control.FieldName}': the .resx payload for '{resourceKey}' is not a readable " +
                "ImageListStreamer - its images are not extracted. Export them from the original project by hand " +
                "and reference them from Assets/.");
            return;
        }

        var assetPaths = new List<string>(imageList.Images.Count);
        for (var index = 0; index < imageList.Images.Count; index++)
        {
            var assetPath = FormAssetPath(formModel, $"{control.FieldName}_{index}.png");
            assetsToCopy[assetPath] = imageList.Images[index];
            assetPaths.Add(assetPath);
        }

        imageListAssets[control.FieldName] = assetPaths;
        warnings.Add(
            $"ImageList '{control.FieldName}': {assetPaths.Count} image(s) of {imageList.ImageWidth}x" +
            $"{imageList.ImageHeight} were extracted to {assetPaths[0]} .. " +
            $"{Path.GetFileName(assetPaths[^1])}. Controls that took an image from it by ImageIndex are wired up " +
            "where Avalonia has somewhere to put one; the rest are listed separately.");
    }

    /// <summary>
    /// Rewrites <c>SomeControl.ImageIndex</c> into the <c>Image</c> property the rest of the
    /// pipeline already understands - the same shape a <c>pictureBox1.Image</c> resource ends up
    /// in - so an extracted ImageList image reaches emission through the ordinary path.
    /// </summary>
    /// <remarks>
    /// The list is inherited from the owner when the control does not name one itself, because
    /// that is how WinForms resolves it: a <c>ToolStripItem</c> has an <c>ImageIndex</c> of its
    /// own but takes the <c>ImageList</c> from the ToolStrip that owns it.
    /// </remarks>
    private static void ResolveImageListReferences(
        FormModel formModel, IReadOnlyDictionary<string, IReadOnlyList<string>> imageListAssets, List<string> warnings)
    {
        var owners = BuildOwnerMap(formModel);

        // Resolved for every control before any of them is rewritten: an owner's ImageList is
        // still needed by its children, so consuming it as the owner is visited would leave
        // whichever items happen to come later in the walk with nothing to look up.
        var listsInScope = formModel.Controls.Values.ToDictionary(
            control => control.FieldName,
            control => OwnedImageListName(control, owners, imageListAssets),
            StringComparer.Ordinal);

        foreach (var control in formModel.Controls.Values)
        {
            var declaredList = listsInScope[control.FieldName];

            // Both are consumed either way: leaving them behind would only make an emitter warn
            // about a property it has no Avalonia counterpart for.
            var hasIndex = control.Properties.TryGetValue("ImageIndex", out var indexValue);
            var hasKey = control.Properties.TryGetValue("ImageKey", out var keyValue);
            control.Properties.Remove("ImageList");
            control.Properties.Remove("ImageIndex");
            control.Properties.Remove("ImageKey");

            // The designer writes one or the other; an empty key is its "none".
            if (hasKey && keyValue is PropertyValue.Literal { Value: string { Length: > 0 } imageKey } && declaredList is not null)
            {
                // The keys come from the list's SetKeyName calls, which name an index.
                if (!formModel.Controls.TryGetValue(declaredList, out var listControl)
                    || !listControl.ImageKeys.TryGetValue(imageKey, out var keyedIndex))
                {
                    warnings.Add(
                        $"'{control.FieldName}.ImageKey' names '{imageKey}', which '{declaredList}' declares no key for " +
                        "(Images.SetKeyName) - no image is set on the generated element.");
                    continue;
                }

                indexValue = new PropertyValue.Literal(keyedIndex);
                hasIndex = true;
            }
            else if (hasKey && !hasIndex && keyValue is PropertyValue.Literal { Value: string { Length: > 0 } })
            {
                warnings.Add(
                    $"'{control.FieldName}.ImageKey' names an image by key, but no ImageList with readable images is in " +
                    "scope for it - set the image by hand from Assets/.");
                continue;
            }

            if (!hasIndex || declaredList is null)
            {
                continue;
            }

            if (indexValue is not PropertyValue.Literal { Value: int imageIndex }
                || imageIndex < 0
                || imageIndex >= imageListAssets[declaredList].Count)
            {
                warnings.Add(
                    $"'{control.FieldName}.ImageIndex' does not point at an image in '{declaredList}' - no image is " +
                    "set on the generated element.");
                continue;
            }

            control.Properties["Image"] = new PropertyValue.Literal($"/{imageListAssets[declaredList][imageIndex]}");
        }
    }

    /// <summary>
    /// The decoded ImageList this control draws from: its own if it names one, otherwise its
    /// owner's, walking up until one is found.
    /// </summary>
    private static string? OwnedImageListName(
        ControlModel control,
        IReadOnlyDictionary<string, ControlModel> owners,
        IReadOnlyDictionary<string, IReadOnlyList<string>> imageListAssets)
    {
        for (var current = control; current is not null; current = owners.GetValueOrDefault(current.FieldName))
        {
            if (current.Properties.TryGetValue("ImageList", out var value)
                && value is PropertyValue.ControlReference(var listFieldName)
                && imageListAssets.ContainsKey(listFieldName))
            {
                return listFieldName;
            }
        }

        return null;
    }

    /// <summary>Child field name to its parent - the link ControlModel deliberately does not carry.</summary>
    private static Dictionary<string, ControlModel> BuildOwnerMap(FormModel formModel)
    {
        var owners = new Dictionary<string, ControlModel>(StringComparer.Ordinal);

        foreach (var parent in formModel.Controls.Values)
        {
            foreach (var child in parent.Children.Concat(parent.Panel1Children).Concat(parent.Panel2Children))
            {
                owners[child.FieldName] = parent;
            }
        }

        return owners;
    }

    /// <summary>"pictureBox1" for the resx key "pictureBox1.Image".</summary>
    private static string OwnerOf(string resourceKey)
    {
        var lastDot = resourceKey.LastIndexOf('.');
        return lastDot < 0 ? resourceKey : resourceKey[..lastDot];
    }

    /// <summary>
    /// A tailored Unsupported entry per Component-kind class the source project defines, so a
    /// `new DemoComponent()` field reports "your own IComponent, move it to a service" instead
    /// of the registry's generic "no mapping registered for type X" fallback. Components have
    /// no visual representation at all, so unlike UserControls there is nothing to emit.
    /// </summary>
    private static IEnumerable<IControlMapper> ProjectComponentMappers(
        IReadOnlyList<DesignerFilePairing> allPairings, IReadOnlySet<string> carriedOver) =>
        allPairings
            .Where(p => p.Kind == WinFormsArtifactKind.Component)
            .Select(p => new UnsupportedControlMapper(
                p.ClassName,
                // Neither kind emits an element, but they are not the same news: a component whose
                // source was copied in and given a real field is converted - just not as a control -
                // which is exactly what FeatureElsewhere means. Saying NoAvaloniaApi for both put a
                // working component in the red "unsupported" count and in the checklist's
                // needs-attention list, contradicting the guidance printed beside it.
                carriedOver.Contains(p.ClassName)
                    ? UnsupportedDisposition.FeatureElsewhere
                    : UnsupportedDisposition.NoAvaloniaApi,
                carriedOver.Contains(p.ClassName)
                    ? $"'{p.ClassName}' is a Component defined by this project - no visual representation, so no control "
                        + "mapping. Its source names nothing that would not survive the conversion, so it is copied into "
                        + "the generated project and a real field is emitted for it."
                    : $"'{p.ClassName}' is a Component defined by this project - it has no visual representation to convert. "
                        + "Its code is plain .NET and works unchanged; move its construction out of View code-behind into a service/ViewModel."));

    /// <summary>
    /// Every project-defined Component whose source can be carried over verbatim, with the reason
    /// reported for each one that cannot.
    /// </summary>
    /// <summary>
    /// Model types a Form or UserControl declares inside itself, lifted into <c>Models/</c>.
    /// </summary>
    /// <remarks>
    /// A WinForms form routinely keeps its row type as a private nested class. That type is plain
    /// .NET and comes across fine - but nested inside a class this converter does not carry over,
    /// it only ever reached the generated project inside the "NOT COMPILED" comment block, so the
    /// code a human then migrates had no type to name. Same safety rule as a carried-over
    /// component: anything mentioning something that does not survive is refused and reported.
    /// </remarks>
    private static CarriedModelTypes CarryOverModelTypes(
        IReadOnlyList<DesignerFilePairing> pairings, string projectName, SemanticProjectContext semantics, SourceCache sources)
    {
        var warnings = new List<string>();
        var byTypeName = new Dictionary<string, ModelTypeInfo>(StringComparer.Ordinal);
        var winFormsTypeNames = new ControlMappingRegistry().Mappers.Keys.ToHashSet(StringComparer.Ordinal);
        var otherClassNames = pairings.Select(p => p.ClassName).ToHashSet(StringComparer.Ordinal);
        var carried = new List<(string, string)>();
        var declarations = new List<(DesignerFilePairing Pairing, TypeDeclarationSyntax Nested)>();

        foreach (var pairing in pairings.Where(p => p.PrimaryFilePath is not null && File.Exists(p.PrimaryFilePath)))
        {
            var root = sources.Tree(pairing.PrimaryFilePath!).GetRoot();

            var owner = root.DescendantNodes()
                .OfType<ClassDeclarationSyntax>()
                .FirstOrDefault(c => c.Identifier.ValueText == pairing.ClassName);

            if (owner is not null)
            {
                declarations.AddRange(owner.Members.OfType<TypeDeclarationSyntax>().Select(nested => (pairing, nested)));
            }
        }

        // Models/ is one namespace, so two Forms that each declare a `Row` can have only one of them
        // there. The same declaration twice (a copied helper type) is still one type; two different
        // ones are not, and whichever came first would silently answer for the other - its
        // properties deciding what the second Form's bindings and initializers may say. Neither
        // is carried, and the reason is reported.
        foreach (var group in declarations.GroupBy(d => d.Nested.Identifier.ValueText, StringComparer.Ordinal))
        {
            var typeName = group.Key;
            var (pairing, nested) = group.First();

            if (group.Select(d => d.Nested.NormalizeWhitespace().ToFullString()).Distinct(StringComparer.Ordinal).Count() > 1)
            {
                warnings.Add(
                    $"'{typeName}' is declared inside {string.Join(" and ", group.Select(d => $"'{d.Pairing.ClassName}'").Distinct(StringComparer.Ordinal))} "
                    + "with different members, and Models/ can hold only one type of that name - neither was carried. "
                    + "Rename one of them in the source and convert again.");
                continue;
            }

            if (!ComponentSourceAnalyzer.TryCarryOverNestedType(
                    nested, $"{projectName}.Models", winFormsTypeNames, otherClassNames, out var source, out var reason))
            {
                warnings.Add(
                    $"'{typeName}', a type declared inside '{pairing.ClassName}', was not carried into Models/: {reason}.");
            }

            // Then the compilation without WinForms: a base class from a vendor suite names nothing
            // the syntactic check knows, and is exactly as absent from the generated project.
            else if (semantics.NestedTypeProblem(pairing.FullyQualifiedName, typeName) is { } semanticProblem)
            {
                warnings.Add(
                    $"'{typeName}', a type declared inside '{pairing.ClassName}', was not carried into Models/: it does not compile "
                    + $"without the WinForms and vendor assemblies ({semanticProblem}).");
            }
            else
            {
                carried.Add(($"Models/{typeName}.cs", source));
                byTypeName[typeName] = new ModelTypeInfo(
                    typeName,
                    $"{projectName}.Models",
                    ComponentSourceAnalyzer.SettableAutoPropertyNames(nested));
            }
        }

        return new CarriedModelTypes(new ModelTypeContext(byTypeName, $"{projectName}.Models"), carried, warnings);
    }

    /// <summary>
    /// What one pass over the project's nested types produced: the files to write, the warnings
    /// to report, and - the reason this runs before planning at all - the vocabulary a handler
    /// body may use inside an object initializer.
    /// </summary>
    private sealed record CarriedModelTypes(
        ModelTypeContext Context,
        IReadOnlyList<(string RelativePath, string Text)> Files,
        IReadOnlyList<string> Warnings);

    private static List<CarriedOverComponent> CarryOverProjectComponents(
        IReadOnlyList<DesignerFilePairing> allPairings, string projectName, List<string> warnings, SourceCache sources)
    {
        var winFormsTypeNames = new ControlMappingRegistry().Mappers.Keys.ToHashSet(StringComparer.Ordinal);
        var carried = new List<CarriedOverComponent>();

        foreach (var pairing in allPairings.Where(p => p.Kind == WinFormsArtifactKind.Component))
        {
            // Another class this project declares is not carried over with it, so naming one would
            // leave the copied file referring to something that does not exist there.
            var otherClassNames = allPairings
                .Where(p => p.ClassName != pairing.ClassName)
                .Select(p => p.ClassName)
                .ToHashSet(StringComparer.Ordinal);

            if (ComponentSourceAnalyzer.TryCarryOver(
                    pairing, $"{projectName}.Components", winFormsTypeNames, otherClassNames, out var component, out var reason, sources))
            {
                carried.Add(component);
            }
            else
            {
                warnings.Add($"Component '{pairing.ClassName}' was not carried over: {reason}.");
            }
        }

        return carried;
    }

    /// <summary>
    /// What one converted artifact still needs a human for, taken from the plan rather than from
    /// the emitted text - the same <c>IsUnfinished</c> predicate the code emitters use.
    /// </summary>
    private static ArtifactMigrationSummary SummarizeMigration(
        string sourceArtifactName,
        string relativeFolder,
        string viewClassName,
        string viewModelClassName,
        FormMigrationPlan plan)
    {
        var viewPath = CombineOutputFolder("Views", relativeFolder) + $"/{viewClassName}.axaml.cs";
        var viewModelPath = CombineOutputFolder("ViewModels", relativeFolder) + $"/{viewModelClassName}.cs";

        var unfinished = plan.CodeBehindHandlers
            .Where(h => h.IsUnfinished)
            .Select(h => new UnfinishedMember(viewPath, h.MethodName, h.OriginalMethodName, FirstLineOf(h.RemainingBody)))
            .Concat(plan.ViewModelCommands
                .Where(c => c.IsUnfinished)
                .Select(c => new UnfinishedMember(viewModelPath, c.CommandMethodName, c.OriginalMethodName, FirstLineOf(c.RemainingBody))))
            .ToList();

        return new ArtifactMigrationSummary(
            sourceArtifactName,
            unfinished,
            [.. plan.PreservedMembers.Select(m => m.Name).Where(n => n.Length > 0)]);
    }

    private static string CombineOutputFolder(string root, string relativeFolder) =>
        string.IsNullOrEmpty(relativeFolder) ? root : $"{root}/{relativeFolder}";

    /// <summary>
    /// The first line of what is left that is code - the checklist names the statement that stopped
    /// the translation, and a comment above it says nothing about where the work is.
    /// </summary>
    private static string FirstLineOf(string body)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return lines.FirstOrDefault(l => !l.StartsWith("//", StringComparison.Ordinal)) ?? lines.FirstOrDefault() ?? "";
    }

    /// <summary>
    /// Resolves every discovered Form to the View it will be emitted as, keyed by the original
    /// WinForms class name - which is what a handler body writes in <c>new SettingsForm()</c>.
    /// </summary>
    /// <summary>
    /// One artifact read off disk: its designer walked into a control graph, and its code-behind
    /// analysed. Everything the conversion needs before it can decide anything.
    /// </summary>
    private sealed record ParsedArtifact(
        DesignerFilePairing Pairing,
        string RelativeFolder,
        FormModel FormModel,
        CodeBehindModel CodeBehind,
        ResxDocument Resx,
        IReadOnlyList<string> WalkWarnings);

    /// <summary>
    /// Parsing only - no warnings are reported and no assets resolved here, so that the main loop
    /// below keeps saying everything in the order it always did.
    /// </summary>
    private ParsedArtifact ParseArtifact(
        string projectDirectory,
        DesignerFilePairing pairing,
        IReadOnlyList<DesignerFilePairing> allPairings,
        IReadOnlyDictionary<string, string> customControls,
        IReadOnlyDictionary<string, UserMapping> userMappings,
        VendorCatalog vendors,
        SourceCache sources)
    {
        // Visual inheritance: every base Form of this project's own whose designer has to run
        // first, root first - each walk continues from the one before, as InitializeComponent
        // runs at construction. Avalonia XAML has no inheritance to map this onto, so the View is
        // flattened; without this the derived View silently lost every inherited control.
        var bases = InheritanceChain(pairing, allPairings);

        // `@event` and friends: a name no generated file can carry. Every file of this artifact,
        // its bases included, is read through the same renaming, so they keep agreeing.
        var keywordNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in bases.Append(pairing).SelectMany(p => new[] { p.DesignerFilePath, p.PrimaryFilePath }))
        {
            if (file is not null && File.Exists(file))
            {
                if (sources.Text(file).Contains('@', StringComparison.Ordinal))
                {
                    KeywordIdentifierRenamer.CollectDeclared(sources.Tree(file), keywordNames);
                }
            }
        }

        string ReadSource(string path) => KeywordIdentifierRenamer.Rename(sources.Text(path), keywordNames);

        CodeBehindModel AnalyzeCodeBehind(string? path, FormModel model, string? className = null) =>
            path is not null && File.Exists(path)
                ? _codeBehindAnalyzer.Analyze(ReadSource(path), path, model, className)
                : _codeBehindAnalyzer.Analyze(path, model, className);

        DesignerWalkResult? inherited = null;
        foreach (var basePairing in bases)
        {
            inherited = _designerSyntaxWalker.Walk(
                ReadSource(basePairing.DesignerFilePath!), basePairing.DesignerFilePath!,
                basePairing.ClassName, basePairing.Namespace, _resxReader.Read(basePairing.ResxFilePath), inherited,
                vendors, VendorBaseOf(basePairing, allPairings, vendors) is not null);
        }

        var designerContent = ReadSource(pairing.DesignerFilePath!);
        var resx = _resxReader.Read(pairing.ResxFilePath);
        var vendorBase = VendorBaseOf(pairing, allPairings, vendors);
        var walkResult = _designerSyntaxWalker.Walk(
            designerContent, pairing.DesignerFilePath!, pairing.ClassName, pairing.Namespace, resx, inherited,
            vendors, vendorBase is not null);

        // Before the tree is built, so that nothing from here on - mappers, event and property
        // tables, the planner - ever sees the subclass name instead of the control it is. The
        // project's own subclass of a vendor control (`MyEdit : TextEdit`) is that vendor control,
        // and is converted with it below.
        var customControlWarnings = new List<string>();
        foreach (var control in walkResult.Form.Controls.Values.OrderBy(c => c.FieldName, StringComparer.Ordinal))
        {
            if (!customControls.TryGetValue(control.ClrTypeName, out var resolvedBase))
            {
                continue;
            }

            if (userMappings.TryGetValue(resolvedBase, out var baseMapping)
                && baseMapping.As is { } asTarget && !UserMappings.BaseTypeTargets.Contains(asTarget))
            {
                UserMappings.Retype(control, baseMapping);
            }
            else if (vendors.ResolveSimpleName(resolvedBase) is { } vendorBaseControl)
            {
                control.VendorTypeName = vendorBaseControl.FullName;
            }
            else
            {
                control.DeclaredClrTypeName = control.ClrTypeName;
                control.ClrTypeName = resolvedBase;
            }
        }

        // DevExpress and Telerik: rebuilt into WinForms shapes and converted, before anything below
        // looks at the controls - see VendorDesignerNormalizer.
        walkResult = VendorDesignerNormalizer.Normalize(walkResult, vendors, vendorBase);

        foreach (var control in walkResult.Form.Controls.Values.OrderBy(c => c.FieldName, StringComparer.Ordinal))
        {
            if (control.VendorTypeName is null
                && control.DeclaredClrTypeName is null
                && userMappings.TryGetValue(control.ClrTypeName, out var userMapping)
                && userMapping.As is { } asType && !UserMappings.BaseTypeTargets.Contains(asType))
            {
                UserMappings.Retype(control, userMapping);
            }
        }

        customControlWarnings.AddRange(VendorConversionNotes(walkResult.Form));

        foreach (var mapped in walkResult.Form.Controls.Values
                     .Where(c => c.VendorTypeName is null && c.DeclaredClrTypeName is { } declared && !customControls.ContainsKey(declared))
                     .GroupBy(c => c.DeclaredClrTypeName!)
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var fields = string.Join(", ", mapped.Select(c => $"'{c.FieldName}'").Order(StringComparer.Ordinal));
            customControlWarnings.Add(
                $"{fields} ({mapped.Key}) {(mapped.Count() == 1 ? "is" : "are")} converted as {mapped.First().ClrTypeName}, as the "
                + "mappings file says. Only the properties and events it renames come across under the vendor's names; "
                + "anything else the vendor added is listed among the untranslated properties or reported as an unknown event.");
        }

        foreach (var custom in walkResult.Form.Controls.Values
                     .Where(c => c.VendorTypeName is null && c.DeclaredClrTypeName is not null && customControls.ContainsKey(c.DeclaredClrTypeName))
                     .GroupBy(c => c.DeclaredClrTypeName!)
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var fields = string.Join(", ", custom.Select(c => $"'{c.FieldName}'").Order(StringComparer.Ordinal));
            customControlWarnings.Add(
                $"{fields} {(custom.Count() == 1 ? "is a" : "are")} {custom.Key}, this project's own subclass of "
                + $"{custom.First().ClrTypeName}, and {(custom.Count() == 1 ? "is" : "are")} converted as that control. What "
                + $"{custom.Key} adds itself - overridden members, custom painting, its own behaviour - is not carried "
                + "over; any designer property only it declares is listed among the untranslated ones.");
        }
        // Assembling the tree can drop something the designer set - a hosted control's host
        // carries ToolStrip item settings nothing else has a place for - so the builder reports
        // alongside the walker rather than into a void.
        var graphWarnings = new List<string>();
        var formModel = _controlGraphBuilder.Build(walkResult, graphWarnings);

        // Inline lambdas become named methods first, so the analysis below sees them as the
        // handlers they are - with the same rules, and the same report, as a hand-written one.
        var primarySource = pairing.PrimaryFilePath is { } primaryPath && File.Exists(primaryPath)
            ? ReadSource(primaryPath)
            : null;
        var declaredMembers = DeclaredMemberNames(primarySource, pairing.ClassName);

        // `override void OnLoad(EventArgs e)` is a Load handler in all but name - and the View's
        // Avalonia base has no OnLoad to override - so it becomes one before anything reads the
        // bindings. Before the paint layers, because an OnPaint override is a Paint binding.
        var overrides = OverrideHandlerLifter.Lift(
            primarySource, pairing.ClassName, formModel, declaredMembers, OverrideEventMappings);
        if (overrides is not null)
        {
            primarySource = overrides.Source;
            declaredMembers = DeclaredMemberNames(primarySource, pairing.ClassName);
        }

        var paintLayerNotes = PaintLayerInserter.Insert(
            formModel, declaredMembers, pairing.Kind == WinFormsArtifactKind.UserControl);

        var lifted = InlineHandlerLifter.Lift(formModel, declaredMembers);
        var codeBehind = lifted.Count == 0 && overrides is null
            ? AnalyzeCodeBehind(pairing.PrimaryFilePath, formModel)
            : _codeBehindAnalyzer.Analyze(
                lifted.Count == 0
                    ? primarySource!
                    : InlineHandlerLifter.InjectInto(primarySource, pairing.ClassName, pairing.Namespace, lifted),
                pairing.PrimaryFilePath ?? pairing.DesignerFilePath!,
                formModel);
        if (overrides is not null)
        {
            codeBehind = codeBehind with { LiftedOverrides = overrides.LiftedFrom };
        }

        // The base classes' handlers too: the flattened designer wires the base's own events,
        // and their bodies live in the base's code-behind. Nearest base first, so a member a
        // closer class redeclares hides the one further up.
        foreach (var basePairing in Enumerable.Reverse(bases))
        {
            codeBehind = codeBehind.WithInherited(
                AnalyzeCodeBehind(basePairing.PrimaryFilePath, formModel, basePairing.ClassName));
        }

        var inheritanceWarnings = bases.Count == 0
            ? []
            : new[]
            {
                $"'{pairing.ClassName}' derives from {string.Join(" : ", bases.AsEnumerable().Reverse().Select(b => $"'{b.ClassName}'"))}, "
                + "whose designer content it inherits. Avalonia XAML cannot inherit a View, so the generated "
                + $"{NamingConventions.DeriveViewName(pairing.ClassName)} carries the inherited controls and handlers "
                + "itself - a later change to the base View will not reach it.",
            };

        var keywordWarnings = keywordNames.Order(StringComparer.Ordinal)
            .Select(k => $"'@{k}' in {pairing.ClassName} is renamed to '{KeywordIdentifierRenamer.RenamedFrom(k)}': a C# keyword "
                + "cannot be an x:Name, which Avalonia's name generator turns into a field without its '@'.")
            .ToList();

        return new ParsedArtifact(
            pairing,
            GetRelativeFolder(projectDirectory, pairing.DesignerFilePath!),
            formModel,
            codeBehind,
            resx,
            [.. inheritanceWarnings, .. keywordWarnings, .. customControlWarnings, .. walkResult.Warnings, .. graphWarnings, .. paintLayerNotes]);
    }

    /// <summary>
    /// The vendor Form or UserControl base <paramref name="pairing"/> derives from, directly or
    /// through the project's own intermediate classes; null for a plain WinForms one.
    /// </summary>
    private static VendorBaseType? VendorBaseOf(
        DesignerFilePairing pairing, IReadOnlyList<DesignerFilePairing> allPairings, VendorCatalog vendors)
    {
        var byName = allPairings
            .GroupBy(p => p.ClassName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.SelectMany(p => p.BaseTypeNames).ToList(), StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>(pairing.BaseTypeNames);
        while (pending.Count > 0)
        {
            var name = pending.Dequeue();
            if (!visited.Add(name))
            {
                continue;
            }

            if (vendors.BaseTypeNamed(name) is { } vendorBase)
            {
                return vendorBase;
            }

            foreach (var next in byName.GetValueOrDefault(name) ?? [])
            {
                pending.Enqueue(next);
            }
        }

        return null;
    }

    /// <summary>
    /// One line per vendor, per artifact, naming what each vendor control became - a project built
    /// on DevExpress converts dozens of them, and a line apiece would bury everything else.
    /// </summary>
    private static IEnumerable<string> VendorConversionNotes(FormModel formModel)
    {
        foreach (var vendor in formModel.Controls.Values
                     .Where(c => c.VendorTypeName is not null && c.DeclaredClrTypeName is not null)
                     .GroupBy(c => c.VendorTypeName!.Split('.')[0], StringComparer.Ordinal)
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var conversions = vendor
                .GroupBy(c => (Written: c.DeclaredClrTypeName!, Target: c.ClrTypeName))
                .OrderBy(g => g.Key.Written, StringComparer.Ordinal)
                .ThenBy(g => g.Key.Target, StringComparer.Ordinal)
                .Select(g =>
                {
                    // A designer local's key and a linked item's copy carry a suffix the reader never wrote.
                    var who = g.Select(c => c.FieldName.Split('@', '#')[0]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
                    return $"{g.Key.Written} → {g.Key.Target} ({string.Join(", ", who)})";
                });

            yield return
                $"{(vendor.Key == "Telerik" ? "Telerik" : "DevExpress")} controls are converted through the built-in {vendor.Key} support: "
                + $"{string.Join("; ", conversions)}. Only what that support knows about each control comes across under the "
                + "vendor's names; anything else it sets is listed among the untranslated properties.";
        }
    }

    /// <summary>
    /// The project's own classes that derive - directly or through each other - from a WinForms
    /// control this converter maps, each with that WinForms type.
    /// </summary>
    /// <remarks>
    /// Read from the base lists alone, like the rest of discovery: a class deriving from
    /// <c>Button</c> is a Button for every purpose the conversion has. Form and UserControl are not
    /// in the registry, so their subclasses never land here - they are artifacts of their own.
    /// </remarks>
    /// <remarks>
    /// A chain may also end at a control this converter knows only through a mapping - the user's
    /// <c>--mappings</c> entry or a built-in vendor one (<c>MyEdit : TextEdit</c>). The value is then
    /// that name, and the caller converts the control as the mapping says.
    /// </remarks>
    private static Dictionary<string, string> CustomControlBaseTypes(
        IReadOnlyList<DesignerFilePairing> allPairings,
        VendorCatalog vendors,
        IReadOnlyDictionary<string, UserMapping> userMappings)
    {
        var mapped = DefaultControlMappers.All.Select(m => m.WinFormsTypeName)
            .Concat(userMappings.Values.Where(m => m.As is null || !UserMappings.BaseTypeTargets.Contains(m.As)).Select(m => m.SourceType))
            .Concat(vendors.Controls.Select(c => c.SimpleName).Where(n => vendors.ResolveSimpleName(n) is not null))
            .ToHashSet(StringComparer.Ordinal);
        var candidates = allPairings
            .Where(p => p.Kind == WinFormsArtifactKind.Other)
            .GroupBy(p => p.ClassName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.SelectMany(p => p.BaseTypeNames).Distinct().ToList(), StringComparer.Ordinal);

        string? Resolve(string className, HashSet<string> visiting)
        {
            if (!candidates.TryGetValue(className, out var bases) || !visiting.Add(className))
            {
                return null;
            }

            foreach (var baseName in bases)
            {
                if (mapped.Contains(baseName))
                {
                    return baseName;
                }

                if (Resolve(baseName, visiting) is { } resolved)
                {
                    return resolved;
                }
            }

            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var className in candidates.Keys.Order(StringComparer.Ordinal))
        {
            if (Resolve(className, new HashSet<string>(StringComparer.Ordinal)) is { } winFormsBase)
            {
                result[className] = winFormsBase;
            }
        }

        return result;
    }

    /// <summary>Only the static tables matter for which overrides lift, so one registry serves every run.</summary>
    private static readonly EventMappingRegistry OverrideEventMappings = new();

    /// <summary>Every member name the class's hand-written half declares - what a lifted handler must not collide with.</summary>
    private static HashSet<string> DeclaredMemberNames(string? source, string className)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (source is null)
        {
            return names;
        }

        foreach (var declaration in CSharpSyntaxTree.ParseText(source).GetRoot()
                     .DescendantNodes().OfType<ClassDeclarationSyntax>()
                     .Where(c => c.Identifier.ValueText == className))
        {
            foreach (var member in declaration.Members)
            {
                switch (member)
                {
                    case MethodDeclarationSyntax method:
                        names.Add(method.Identifier.ValueText);
                        break;
                    case PropertyDeclarationSyntax property:
                        names.Add(property.Identifier.ValueText);
                        break;
                    case FieldDeclarationSyntax field:
                        names.UnionWith(field.Declaration.Variables.Select(v => v.Identifier.ValueText));
                        break;
                }
            }
        }

        return names;
    }

    /// <summary>
    /// The base classes of <paramref name="pairing"/> that are this project's own designer
    /// artifacts of the same kind, root first. Stops at the first base that is not one - a
    /// framework type, an intermediate class with no designer (whose base is followed further,
    /// since it adds no InitializeComponent of its own), or a cycle.
    /// </summary>
    private static List<DesignerFilePairing> InheritanceChain(
        DesignerFilePairing pairing,
        IReadOnlyList<DesignerFilePairing> allPairings)
    {
        var chain = new List<DesignerFilePairing>();
        var seen = new HashSet<DesignerFilePairing>(ReferenceEqualityComparer.Instance) { pairing };
        var current = pairing;

        while (true)
        {
            var candidates = current.BaseTypeNames
                .SelectMany(name => allPairings.Where(p => p.ClassName == name && p.Kind == pairing.Kind))
                .Distinct()
                .ToList();

            // Same simple name in two namespaces: the one beside the derived class is what an
            // unqualified base name binds to; anything still ambiguous is left alone.
            if (candidates.Count > 1)
            {
                candidates = candidates.Where(c => c.Namespace == current.Namespace).ToList();
            }

            if (candidates.Count != 1 || !seen.Add(candidates[0]))
            {
                break;
            }

            current = candidates[0];
            if (current.DesignerFilePath is not null)
            {
                chain.Add(current);
            }
        }

        chain.Reverse();
        return chain;
    }

    /// <summary>
    /// What a browser head cannot do, said once per conversion rather than discovered at runtime.
    /// </summary>
    /// <remarks>
    /// These are limits of the platform, not of the conversion, so none of them is a reason to
    /// refuse <c>--with-web</c> - they go into the report and into MIGRATION.md, which is where
    /// everything this converter deliberately leaves to a human already lives.
    /// </remarks>
    private static IEnumerable<string> WebHeadWarnings(
        IReadOnlySet<string> requiredPackages,
        IReadOnlyList<NotifyIconInfo> notifyIcons,
        string? splitMainFormClassName)
    {
        var unsupported = requiredPackages
            .Where(AvaloniaProjectScaffolder.BrowserUnsupportedPackages.Contains)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        if (unsupported.Count > 0)
        {
            yield return
                $"Web head: {string.Join(", ", unsupported)} build for the browser but throw "
                + "PlatformNotSupportedException there. The desktop head is unaffected; rework or guard those "
                + "call sites before relying on the browser build.";
        }

        if (notifyIcons.Count > 0)
        {
            yield return
                "Web head: the TrayIcon in App.axaml has no counterpart in a browser - there is no system tray. "
                + "It stays for the desktop head and is inert in the browser.";
        }

        if (splitMainFormClassName is not null)
        {
            yield return
                $"Web head: '{splitMainFormClassName}' is emitted as a UserControl with a generated Window "
                + "wrapper, because Avalonia's browser backend offers only a single-view lifetime. Every *other* "
                + "Form is still a Window: opening one (Show/ShowDialog) works on the desktop head and throws in "
                + "the browser, as does anything reaching the hosting Window (Close, Title, WindowState).";
        }
    }

    /// <summary>
    /// The desktop-head Window for a main View that had to be rooted at a UserControl. Its
    /// forwarders take each handler's own EventArgs type, which is what the View declares and
    /// therefore what `e` can be passed through as.
    /// </summary>
    private static WindowWrapperOutput BuildWindowWrapper(
        WindowWrapperEmitter emitter,
        FormModel formModel,
        FormMigrationPlan plan,
        string projectName,
        string relativeFolder,
        string formClassName,
        string viewClassName,
        IReadOnlyList<(string AttributeName, string HandlerMethodName)> deferredWindowEvents)
    {
        var windowClassName = NamingConventions.DeriveWindowName(
            formClassName, new HashSet<string>(StringComparer.Ordinal) { viewClassName });

        var eventArgsTypeNames = deferredWindowEvents
            .GroupBy(e => e.AttributeName, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => plan.CodeBehindHandlers
                         .FirstOrDefault(h => string.Equals(h.MethodName, g.First().HandlerMethodName, StringComparison.Ordinal))
                         ?.EventArgsTypeName
                     ?? "EventArgs",
                StringComparer.Ordinal);

        return new WindowWrapperOutput(
            windowClassName,
            emitter.EmitAxaml(
                formModel, projectName, relativeFolder, viewClassName, windowClassName, deferredWindowEvents),
            emitter.EmitCodeBehind(
                projectName, relativeFolder, viewClassName, windowClassName, deferredWindowEvents, eventArgsTypeNames));
    }

    /// <summary>Every Form resolved to the View it will be emitted as.</summary>
    /// <remarks>
    /// Grouped by the simple name a handler writes, because two Forms in different folders may
    /// share one (every corpus project with an <c>A/MainForm</c> and a <c>B/MainForm</c> does).
    /// Which of them a body means is decided per referencing Form by
    /// <see cref="FormViewsVisibleFrom"/>; keying by the name alone let the last one win silently.
    /// </remarks>
    private static IReadOnlyDictionary<string, IReadOnlyList<(string? Namespace, FormViewInfo View)>> BuildFormViews(
        string projectDirectory, string projectName, IReadOnlyList<DesignerFilePairing> pairings)
    {
        var views = new Dictionary<string, List<(string? Namespace, FormViewInfo View)>>(StringComparer.Ordinal);

        foreach (var pairing in pairings.Where(p => p.Kind == WinFormsArtifactKind.Form))
        {
            var relativeFolder = GetRelativeFolder(projectDirectory, pairing.DesignerFilePath!);
            var view = new FormViewInfo(
                pairing.ClassName,
                NamingConventions.DeriveViewName(pairing.ClassName),
                NamingConventions.NamespaceOf($"{projectName}.Views", relativeFolder));

            if (!views.TryGetValue(pairing.ClassName, out var candidates))
            {
                views[pairing.ClassName] = candidates = [];
            }

            candidates.Add((pairing.Namespace, view));
        }

        return views.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<(string? Namespace, FormViewInfo View)>)kv.Value,
            StringComparer.Ordinal);
    }

    /// <summary>
    /// The Forms a handler in <paramref name="referencing"/> can name by their simple name.
    /// </summary>
    /// <remarks>
    /// A unique name is unambiguous. A shared one resolves the way C# resolves it - a type in the
    /// referencing class's own namespace wins over everything a <c>using</c> brings in - and is
    /// otherwise left out, so the handler stays un-migrated rather than opening the wrong View.
    /// </remarks>
    private static IReadOnlyDictionary<string, FormViewInfo> FormViewsVisibleFrom(
        IReadOnlyDictionary<string, IReadOnlyList<(string? Namespace, FormViewInfo View)>> formViews,
        DesignerFilePairing referencing)
    {
        var visible = new Dictionary<string, FormViewInfo>(StringComparer.Ordinal);
        foreach (var (name, candidates) in formViews)
        {
            if (candidates.Count == 1)
            {
                visible[name] = candidates[0].View;
                continue;
            }

            var sameNamespace = candidates.Where(c => c.Namespace == referencing.Namespace).ToList();
            if (sameNamespace.Count == 1)
            {
                visible[name] = sameNamespace[0].View;
            }
        }

        return visible;
    }

    /// <summary>
    /// Resolves every discovered UserControl to the View it will be emitted as, and assigns one
    /// xmlns prefix per distinct View namespace. Prefixes are positional ("uc0", "uc1", ...)
    /// rather than derived from the folder name, so they stay valid XML names whatever the
    /// source folders are called, and deterministic for the golden-file snapshot tests.
    /// </summary>
    /// <param name="externalUserControls">
    /// UserControls contributed by other projects of the same solution. They share the prefix
    /// counter with this project's own, since a prefix only has to be unique within the document
    /// it is declared on; a name this project defines itself wins, exactly as the C# compiler
    /// would resolve it.
    /// </param>
    private static IReadOnlyList<UserControlViewInfo> BuildUserControlViews(
        string projectDirectory,
        string projectName,
        IReadOnlyList<DesignerFilePairing> pairings,
        IReadOnlyList<ExternalUserControl> externalUserControls)
    {
        var prefixesByNamespace = new Dictionary<string, string>(StringComparer.Ordinal);
        var views = new List<UserControlViewInfo>();
        var claimedTypeNames = new HashSet<string>(StringComparer.Ordinal);

        string PrefixFor(string viewNamespace)
        {
            if (!prefixesByNamespace.TryGetValue(viewNamespace, out var prefix))
            {
                prefix = $"uc{prefixesByNamespace.Count}";
                prefixesByNamespace[viewNamespace] = prefix;
            }

            return prefix;
        }

        foreach (var pairing in pairings.Where(p => p.Kind == WinFormsArtifactKind.UserControl))
        {
            var relativeFolder = GetRelativeFolder(projectDirectory, pairing.DesignerFilePath!);
            var viewNamespace = NamingConventions.NamespaceOf($"{projectName}.Views", relativeFolder);

            claimedTypeNames.Add(pairing.ClassName);
            views.Add(new UserControlViewInfo(
                pairing.ClassName,
                NamingConventions.DeriveViewName(pairing.ClassName),
                viewNamespace,
                PrefixFor(viewNamespace)));
        }

        foreach (var external in externalUserControls)
        {
            if (!claimedTypeNames.Add(external.WinFormsTypeName))
            {
                continue;
            }

            views.Add(new UserControlViewInfo(
                external.WinFormsTypeName,
                external.ViewClassName,
                external.ViewNamespace,
                PrefixFor(external.ViewNamespace),
                external.AssemblyName));
        }

        return views;
    }

    /// <summary>
    /// Real Designer.cs almost never assigns NotifyIcon.Icon as a literal path (it's usually a
    /// resx resource lookup or a dynamically computed Icon) - ExpressionEvaluator only
    /// recognizes the literal-path `new Icon("app.ico")` shape. When it does resolve, and the
    /// file is really there, the icon is copied into the generated project's Assets/ folder so
    /// the emitted TrayIcon reference actually points at something.
    /// </summary>
    /// <remarks>
    /// Otherwise <see cref="NotifyIconInfo.IconAssetPath"/> stays null and the scaffolder emits
    /// the TrayIcon block commented out. Avalonia resolves TrayIcon.Icon at run time, so naming
    /// an asset the conversion never produced is not a build error - it is a
    /// FileNotFoundException thrown out of App.Initialize(), before any window opens, which
    /// took down the whole generated app.
    /// </remarks>
    /// <summary>
    /// A NotifyIcon's <c>ContextMenuStrip</c> as Avalonia's <c>TrayIcon.Menu</c> wants it.
    /// </summary>
    /// <remarks>
    /// The item tree itself is already parsed - it is the same <c>ContextMenuStrip</c> control a
    /// regular control's <c>ContextMenuStrip</c> property points at, and AxamlEmitter emits that
    /// one as a <c>Control.ContextMenu</c>. A tray icon cannot use that: it lives in App.axaml,
    /// outside any View, and the OS draws its menu - hence the separate, much smaller shape.
    /// </remarks>
    private static IReadOnlyList<TrayMenuItemInfo> BuildTrayMenu(
        ControlModel component, FormModel formModel, List<string> warnings)
    {
        if (!component.Properties.TryGetValue("ContextMenuStrip", out var value)
            || value is not PropertyValue.ControlReference(var fieldName)
            || !formModel.Controls.TryGetValue(fieldName, out var menu)
            || menu.ClrTypeName != "ContextMenuStrip")
        {
            return [];
        }

        var items = ConvertTrayMenuItems(menu.Children, component.FieldName, warnings);
        return items;
    }

    private static IReadOnlyList<TrayMenuItemInfo> ConvertTrayMenuItems(
        IEnumerable<ControlModel> children, string notifyIconFieldName, List<string> warnings)
    {
        var items = new List<TrayMenuItemInfo>();

        foreach (var child in children)
        {
            if (child.ClrTypeName == "ToolStripSeparator")
            {
                items.Add(new TrayMenuItemInfo("", IsSeparator: true));
                continue;
            }

            if (child.ClrTypeName != "ToolStripMenuItem")
            {
                warnings.Add(
                    $"NotifyIcon '{notifyIconFieldName}': its context menu contains a "
                    + $"'{child.ClrTypeName}' ('{child.FieldName}'), which a native tray menu cannot host - "
                    + "only menu items and separators. It was not emitted.");
                continue;
            }

            // A native menu item is drawn by the OS: a caption and nothing else. The `&` mnemonic
            // is stripped rather than converted, since there is no AccessText to render one.
            var header = child.Properties.TryGetValue("Text", out var text)
                    && text is PropertyValue.Literal { Value: string caption }
                ? WinFormsMnemonics.Convert(caption, MnemonicHandling.Strip)
                : child.FieldName;

            var enabled = !child.Properties.TryGetValue("Enabled", out var enabledValue)
                || enabledValue is not PropertyValue.Literal { Value: false };

            if (child.Events.Any(e => e.EventName == "Click"))
            {
                warnings.Add(
                    $"NotifyIcon '{notifyIconFieldName}': the tray menu item '{child.FieldName}' had a Click "
                    + "handler. Avalonia's NativeMenuItem raises Click as an event, not a XAML attribute, so it "
                    + "is not wired - subscribe to it, or set its Command, from App.axaml.cs.");
            }

            items.Add(new TrayMenuItemInfo(
                header,
                IsSeparator: false,
                IsEnabled: enabled,
                Children: ConvertTrayMenuItems(child.Children, notifyIconFieldName, warnings)));
        }

        return items;
    }

    private static NotifyIconInfo BuildNotifyIconInfo(
        ControlModel component,
        FormModel formModel,
        string projectDirectory,
        IDictionary<string, byte[]> assetsToCopy,
        List<string> warnings)
    {
        var tooltip = component.Properties.TryGetValue("Text", out var textValue) && textValue is PropertyValue.Literal { Value: string text }
            ? text
            : null;

        var menuItems = BuildTrayMenu(component, formModel, warnings);

        // ResolveResourceAssets already recovered this icon from the .resx and staged it under
        // Assets/ - the common real-world shape, and the one this used to give up on. The
        // leading '/' is the XAML form of the path; NotifyIconInfo stores it without.
        if (component.Properties.TryGetValue("Icon", out var resolvedIcon)
            && resolvedIcon is PropertyValue.Literal { Value: string assetReference }
            && assetReference.StartsWith("/Assets/", StringComparison.Ordinal))
        {
            return new NotifyIconInfo(component.FieldName, assetReference[1..], tooltip, menuItems);
        }

        if (component.Properties.TryGetValue("Icon", out var iconValue)
            && iconValue is PropertyValue.Literal { Value: string iconPath }
            && !string.IsNullOrWhiteSpace(iconPath))
        {
            var sourcePath = Path.IsPathRooted(iconPath) ? iconPath : Path.Combine(projectDirectory, iconPath);
            if (File.Exists(sourcePath))
            {
                var assetPath = $"Assets/{Path.GetFileName(iconPath)}";
                assetsToCopy[assetPath] = File.ReadAllBytes(sourcePath);
                return new NotifyIconInfo(component.FieldName, assetPath, tooltip, menuItems);
            }

            warnings.Add(
                $"NotifyIcon '{component.FieldName}': Designer.cs names icon file '{iconPath}', but it was not found at " +
                $"'{sourcePath}' - App.axaml's TrayIcon is emitted commented out; add the icon to Assets/ and uncomment it.");
            return new NotifyIconInfo(component.FieldName, null, tooltip, menuItems);
        }

        // No Icon at all - not an unresolved one. WinForms draws nothing in the tray then, and a
        // TrayIcon without an Icon draws nothing either; it just has no file to go missing.
        if (!component.Properties.ContainsKey("Icon"))
        {
            warnings.Add(
                $"NotifyIcon '{component.FieldName}' has no Icon in Designer.cs, so WinForms never showed it in the tray. "
                + "App.axaml's TrayIcon is emitted without one, which shows nothing either - set TrayIcon.Icon once the "
                + "app has an icon to show.");
            return new NotifyIconInfo(component.FieldName, null, tooltip, menuItems, DeclaresNoIcon: true);
        }

        warnings.Add(
            $"NotifyIcon '{component.FieldName}': couldn't resolve a literal icon file path from Designer.cs (it is usually a " +
            "resx resource) - App.axaml's TrayIcon is emitted commented out, since referencing an icon file the conversion " +
            "cannot produce would throw at startup. Copy the real icon into Assets/ and uncomment the block.");
        return new NotifyIconInfo(component.FieldName, null, tooltip, menuItems);
    }

    internal static string GetRelativeFolder(string projectDirectory, string filePath)
    {
        var relativeDirectory = Path.GetDirectoryName(Path.GetRelativePath(projectDirectory, filePath)) ?? "";

        // A linked file from outside the project (`<Compile Include="..\Other\Form1.cs" />`, a
        // shared project) sits at the project root, as MSBuild shows it - not under a `../Other`
        // folder, which became a namespace segment of `..` and a generated project that did not parse.
        if (relativeDirectory == "." || relativeDirectory.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relativeDirectory))
        {
            return "";
        }

        return relativeDirectory.Replace('\\', '/');
    }
}
