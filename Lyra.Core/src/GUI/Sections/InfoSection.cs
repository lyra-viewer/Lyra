using Lyra.Common;
using Lyra.Common.SystemExtensions;
using Lyra.Imaging.Content;
using Lyra.Imaging.Content.Exif;
using Lyra.Imaging.Content.Status;
using Lyra.Imaging.Content.Textures;
using Lyra.Imaging.Content.Variants;
using Lyra.SdlCore;
using Lyra.UI.Components;
using Lyra.UI.Components.Layout;
using Lyra.UI.Components.Primitives;
using Lyra.UI.SupportingTypes;
using Lyra.UI.Theme;

namespace Lyra.GUI.Sections;

public sealed class InfoSection : IUISection
{
    private readonly VStack _root;

    // File row
    private readonly HStack _fileRow;
    private readonly Label _collectionLabel;
    private readonly Label _dirNavLabel;
    private readonly Label _variantNavLabel;
    private readonly Label _fileNameLabel;
    private readonly Label _fileSizeLabel;

    // Image row
    private readonly HStack _imageRow;
    private readonly Label _formatLabel;
    private readonly Label _dimensionsSeparator;
    private readonly Label _dimensionsLabel;
    private readonly Label _rotationSeparator;
    private readonly Label _rotationPrefix;
    private readonly Label _rotationLabel;

    // Collection row
    private readonly HStack _collectionRow;
    private readonly Label _collectionTypeLabel;
    private readonly Label _directoryNameLabel;
    
    // Displaying row
    private readonly HStack _displayingRow;
    private readonly Label _zoomLabel;
    private readonly Label _displayModeSeparator;
    private readonly Label _displayModePrefix;
    private readonly Label _displayModeLabel;
    private readonly Label _viewLockedLabel;
    private readonly Label _samplingModeLabel;

    // Stage row
    private readonly HStack _stageRow;
    private readonly Label _stagePrefixLabel;
    private readonly Label _stageTextLabel;

    // Large image row
    private readonly HStack _largeImageRow;
    private readonly Label _largeImagePreviewLabel;
    private readonly Label _largeImageTilesLabel;

    // Error row
    private readonly HStack _errorRow;
    private readonly Label _errorPrefixLabel;
    private readonly Label _errorMessageLabel;
    private readonly Label _errorDetailLabel;

    public IComponent Root => _root;

    public InfoSection()
    {
        _fileRow = BuildRow().Children(
            DimPrefix("[File]        "),
            _collectionLabel = ForegroundLabel(),
            _dirNavLabel = HighlightedLabel(),
            _variantNavLabel = new Label("").Color(Palette.SecondaryForeground).Transient(),
            Separator(),
            _fileNameLabel = ForegroundLabel(),
            Separator(),
            _fileSizeLabel = ForegroundLabel());

        _imageRow = BuildRow().Children(
            DimPrefix("[Image]       "),
            _formatLabel = ForegroundLabel(),
            _dimensionsSeparator = Separator(),
            _dimensionsLabel = ForegroundLabel(),
            _rotationSeparator = Separator(),
            _rotationPrefix = DimPrefix("Rotated:"),
            _rotationLabel = ForegroundLabel());

        _collectionRow = BuildRow().Children(
            DimPrefix("[Collection]  "),
            _collectionTypeLabel = ForegroundLabel(),
            Separator(),
            DimPrefix("Dir:"),
            _directoryNameLabel = ForegroundLabel());

        _displayingRow = BuildRow().Children(
            DimPrefix("[Displaying]  "),
            DimPrefix("Zoom:"),
            _zoomLabel = ForegroundLabel(),
            _displayModeSeparator = Separator(),
            _displayModePrefix = DimPrefix("Display Mode:"),
            _displayModeLabel = ForegroundLabel(),
            _viewLockedLabel = new Label("[keep]").Color(Palette.Danger).Transient(),
            Separator(),
            DimPrefix("Sampling:"),
            _samplingModeLabel = ForegroundLabel());

        _stageRow = BuildRow().Children(
            _stagePrefixLabel = DimPrefix(string.Empty),
            _stageTextLabel = ForegroundLabel());

        _largeImageRow = BuildRow().Children(
            DimPrefix("[Large Image] "),
            DimPrefix("Preview:"),
            _largeImagePreviewLabel = ForegroundLabel(),
            Separator(),
            DimPrefix("Tiles:"),
            _largeImageTilesLabel = ForegroundLabel());

        _errorRow = BuildRow().Children(
            _errorPrefixLabel = DimPrefix(ErrorPrefix),
            _errorMessageLabel = new Label("").Color(Palette.Danger).Transient(),
            Separator(),
            _errorDetailLabel = ForegroundLabel().Ellipsize().ExpandH());

        _root = new VStack()
            .ExpandH()
            .ShrinkV()
            .Transient()
            .Align(HAlign.Left)
            .Spacing(2)
            .Padding(8)
            .Children(_fileRow, _imageRow, _collectionRow, _displayingRow, _stageRow, _largeImageRow, _errorRow);
    }

    public void Refresh(UIState state)
    {
        if (state.Composite == null)
        {
            _fileRow.Present = false;
            _imageRow.Present = false;
            _displayingRow.Present = false;
            _collectionRow.Present = false;
            _stageRow.Present = false;
            _largeImageRow.Present = false;
            _errorRow.Present = false;
            return;
        }

        _fileRow.Present = true;
        _imageRow.Present = true;
        _displayingRow.Present = true;
        _collectionRow.Present = true;

        var composite = state.Composite;
        var fileInfo = composite.FileInfo;
        var app = state.AppStates;

        // File row
        _collectionLabel.Text = $"{app.CollectionIndex}/{app.CollectionCount}";

        if (app.ViewMode == ViewMode.Duplicates)
        {
            _dirNavLabel.Present = true;
            _dirNavLabel.Text = $"GROUP-ID: {state.CurrentRecord?.GroupId}";
        }
        else if (app is { DirectoryCount: not null, DirectoryIndex: not null })
        {
            _dirNavLabel.Present = true;
            _dirNavLabel.Text = $"({app.DirectoryIndex}/{app.DirectoryCount})";
        }
        else
        {
            _dirNavLabel.Present = false;
        }
        
        var variantNav = VariantNav(composite.Content as VariantContainer);
        _variantNavLabel.Present = variantNav is not null;
        _variantNavLabel.Text = variantNav ?? "";

        _fileNameLabel.Text = fileInfo.Name;
        _fileSizeLabel.Text = Formatters.SizeToStr(composite.FileSizeBytes);

        // Image row
        _formatLabel.Text = composite.ImageFormatType.Description();

        // Unknown until the decoder has read the header.
        var sized = composite.LogicalWidth > 0 && composite.LogicalHeight > 0;
        _dimensionsSeparator.Present = sized;
        _dimensionsLabel.Present = sized;
        _dimensionsLabel.Text = sized ? $"{composite.LogicalWidth}x{composite.LogicalHeight}" : string.Empty;
        
        var rotation = composite.AppliedOrientation;
        var rotated = rotation is not (ExifOrientation.Normal or ExifOrientation.Unknown);

        _rotationSeparator.Present = rotated;
        _rotationPrefix.Present = rotated;
        _rotationLabel.Present = rotated;

        if (rotated)
            _rotationLabel.Text = rotation.Description();

        // Displaying row
        _zoomLabel.Text = Formatters.ZoomToStr(app.Zoom);
        var hasDisplayMode = app.DisplayMode != DisplayMode.Undefined;
        _displayModeSeparator.Present = hasDisplayMode;
        _displayModePrefix.Present = hasDisplayMode;
        _displayModeLabel.Present = hasDisplayMode;
        _displayModeLabel.Text = hasDisplayMode ? app.DisplayMode.Description() : string.Empty;
        _viewLockedLabel.Present = app.ViewLocked;
        _samplingModeLabel.Text = app.SamplingMode;

        // Collection row
        _collectionTypeLabel.Text = app.CollectionType.Description();
        _directoryNameLabel.Text = $"{fileInfo.DirectoryName}/";

        // Stage row
        if (composite.Stage is { } stage)
        {
            _stagePrefixLabel.Text = StagePrefix(stage);
            _stageTextLabel.Text = stage.Text;
            _stageRow.Present = true;
        }
        else
        {
            _stageRow.Present = false;
        }

        // Large image row
        if (composite.Content is RasterLargeContent large && ShowsLargeImageRow(large))
        {
            _largeImageTilesLabel.Text = (large.TilesTotal != null)
                ? $"{large.TilesReady}/{large.TilesTotal}"
                : "Calculating";

            _largeImagePreviewLabel.Text = composite.State is CompositeState.Ready or CompositeState.Complete
                ? "Ready"
                : composite.State.ToDisplayString();

            _largeImageRow.Present = true;
        }
        else
        {
            _largeImageRow.Present = false;
        }

        // Error row
        if (ProblemOf(composite) is { } problem)
        {
            _errorPrefixLabel.Text = problem.Level switch
            {
                ProblemLevel.Error => ErrorPrefix,
                ProblemLevel.Warning => WarningPrefix,
                _ => NotePrefix
            };
            _errorMessageLabel.Text = problem.Message;
            _errorMessageLabel.Color = problem.Level switch
            {
                ProblemLevel.Error => Palette.Danger,
                ProblemLevel.Warning => Palette.Warning,
                _ => Palette.Foreground
            };
            _errorDetailLabel.Text = problem.Detail;
            _errorRow.Present = true;
        }
        else
        {
            _errorRow.Present = false;
        }
    }

    private static string StagePrefix(LoadStage stage) => $"[{stage.Label}]".PadRight(ErrorPrefix.Length);
    
    private static bool ShowsLargeImageRow(RasterLargeContent large) => large.TilesTotal is not { } total || large.TilesReady < total;

    private const string ErrorPrefix   = "[Error]       ";
    private const string WarningPrefix = "[Warning]     ";
    private const string NotePrefix    = "[Note]        ";

    internal enum ProblemLevel { Error, Warning, Note }

    internal readonly record struct Problem(ProblemLevel Level, string Message, string Detail);
    
    internal static Problem? ProblemOf(Composite composite)
    {
        if (composite is { State: CompositeState.Failed, Failure: { } failure })
            return new Problem(failure.Kind == LoadFailureKind.NothingToShow ? ProblemLevel.Note : ProblemLevel.Error, failure.Message, failure.Description);

        var set = composite.Content as VariantContainer;

        if (set?.LastFailure is { } page)
            return new Problem(ProblemLevel.Error, $"{set.Variants[page.Index].Label}: {page.Failure.Message}", page.Failure.Description);

        if (composite.Warning is { } warning)
            return new Problem(ProblemLevel.Warning, warning.Message, warning.Detail);

        if (set is not null && set.WarningOf(set.ShownIndex) is { } shown)
            return new Problem(ProblemLevel.Warning, $"{set.Variants[set.ShownIndex].Label}: {shown.Message}", shown.Detail);

        return null;
    }

    // ----- helpers -----------------------------------------------------------

    private static HStack BuildRow() =>
        new HStack()
            .Spacing(11)
            .ExpandH()
            .Transient()
            .Align(HAlign.Left);

    /// <summary>What the contact sheet on screen holds: a material's textures, or every material.</summary>
    private static string SheetNav(VariantContainer set, TextureLayout layout)
    {
        if (set.Active is not ContactSheetContent sheet)
            return "[Contact sheet]";

        var unit = set.ActiveIndex == layout.Overview ? "materials" : "textures";
        return $"[Contact sheet {sheet.Cells.Count} {unit}]";
    }

    /// <summary>Where <c>[</c> and <c>]</c> are among the file's pages, frames, sizes or textures; null when there is only one.</summary>
    internal static string? VariantNav(VariantContainer? set)
    {
        if (set is null)
            return null;

        if (set.Textures is { } layout && layout.SourceOf(set.ActiveIndex) is null)
            return SheetNav(set, layout);

        if (set.StepOrder.Count < 2)
            return null;

        var position = 0;
        for (var i = 0; i < set.StepOrder.Count; i++)
        {
            if (set.StepOrder[i] == set.ActiveIndex)
                position = i + 1;
        }

        var kind = set.Kind switch
        {
            VariantKind.Pages => "Page",
            VariantKind.Frames => "Frame",
            VariantKind.Textures => "Texture",
            _ => "Size"
        };

        return position > 0 ? $"[{kind} {position}/{set.StepOrder.Count}]" : $"[{kind} -/{set.StepOrder.Count}]";
    }

    private static Label DimPrefix(string text) =>
        new Label(text).Color(Palette.Dim).Transient();

    private static Label Separator() =>
        new Label("|").Color(Palette.Dim).Transient();

    private static Label ForegroundLabel() =>
        new Label("").Color(Palette.Foreground).Transient();

    private static Label HighlightedLabel() =>
        new Label("").Color(Palette.SelectedForeground).Transient();
}