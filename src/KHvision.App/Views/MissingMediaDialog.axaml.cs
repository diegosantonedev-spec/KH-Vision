using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using KHvision.Core.Enums;
using KHvision.Core.Models;

namespace KHvision.App.Views;

public sealed record MissingMediaDialogResult(
    IReadOnlyDictionary<string, string> RelinkedPaths,
    IReadOnlySet<string> SkippedSourceIds);

public sealed partial class MissingMediaRowViewModel : ObservableObject
{
    [ObservableProperty]
    private string? _resolvedPath;

    [ObservableProperty]
    private bool _isSkipped;

    public MissingMediaRowViewModel(MissingMediaItem item)
    {
        Item = item;
    }

    public MissingMediaItem Item { get; }
    public string SourceId => Item.SourceId;
    public string SourceName => Item.SourceName;
    public ProjectSourceKind Kind => Item.Kind;
    public string KindTag => Item.Kind switch
    {
        ProjectSourceKind.Image => "IMG",
        ProjectSourceKind.Audio => "AUD",
        _ => "VID"
    };

    public bool IsRelinked => !string.IsNullOrWhiteSpace(ResolvedPath);

    public string DisplayPath => IsRelinked ? ResolvedPath! : Item.OriginalPath;

    public string StatusLabel => IsRelinked
        ? "RICOLLEGATO"
        : (IsSkipped ? "SALTATO" : "MANCANTE");

    partial void OnResolvedPathChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            IsSkipped = false;
        }

        OnPropertyChanged(nameof(IsRelinked));
        OnPropertyChanged(nameof(DisplayPath));
        OnPropertyChanged(nameof(StatusLabel));
    }

    partial void OnIsSkippedChanged(bool value)
    {
        if (value)
        {
            ResolvedPath = null;
        }

        OnPropertyChanged(nameof(IsRelinked));
        OnPropertyChanged(nameof(DisplayPath));
        OnPropertyChanged(nameof(StatusLabel));
    }
}

/// <summary>
/// Dialogo Dark Matte per la verifica integrità media e relink rapido (singolo o in blocco per cartella).
/// </summary>
public partial class MissingMediaDialog : Window
{
    private static readonly FilePickerFileType ImageFilter = new("Immagini (PNG, JPG, BMP)")
    {
        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp"]
    };

    private static readonly FilePickerFileType VideoFilter = new("Video / Media (MP4, MOV, MKV, WEBM)")
    {
        Patterns = ["*.mp4", "*.mov", "*.mkv", "*.webm", "*.m4v", "*.avi"]
    };

    private static readonly FilePickerFileType AudioFilter = new("Audio / Musica (MP3, WAV, AAC, FLAC)")
    {
        Patterns = ["*.mp3", "*.wav", "*.aac", "*.m4a", "*.flac", "*.ogg", "*.wma"]
    };

    private readonly ObservableCollection<MissingMediaRowViewModel> _rows = [];
    private Dictionary<MissingMediaRowViewModel, string> _pendingBulkMatches = [];

    public MissingMediaDialog()
        : this([])
    {
    }

    public MissingMediaDialog(IReadOnlyList<MissingMediaItem> missingItems)
    {
        InitializeComponent();

        foreach (var item in missingItems)
        {
            _rows.Add(new MissingMediaRowViewModel(item));
        }

        MissingItemsControl.ItemsSource = _rows;
        UpdateSummary();
    }

    private async void OnRelinkRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MissingMediaRowViewModel row } || StorageProvider is null)
        {
            return;
        }

        FilePickerFileType filter = row.Kind switch
        {
            ProjectSourceKind.Image => ImageFilter,
            ProjectSourceKind.Audio => AudioFilter,
            _ => VideoFilter
        };
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Ricollega '{row.SourceName}'",
            AllowMultiple = false,
            FileTypeFilter = [filter]
        });

        string? pickedPath = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(pickedPath) || !File.Exists(pickedPath))
        {
            return;
        }

        row.ResolvedPath = pickedPath;
        ScanForBulkMatches(Path.GetDirectoryName(pickedPath));
        UpdateSummary();
    }

    private void OnSkipRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MissingMediaRowViewModel row })
        {
            return;
        }

        row.IsSkipped = true;
        _pendingBulkMatches.Remove(row);
        RefreshBulkBanner();
        UpdateSummary();
    }

    private void OnBulkRelinkClick(object? sender, RoutedEventArgs e)
    {
        foreach (var (row, matchedPath) in _pendingBulkMatches)
        {
            if (!row.IsRelinked && File.Exists(matchedPath))
            {
                row.ResolvedPath = matchedPath;
            }
        }

        _pendingBulkMatches.Clear();
        RefreshBulkBanner();
        UpdateSummary();
    }

    private void ScanForBulkMatches(string? directoryPath)
    {
        _pendingBulkMatches.Clear();
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            RefreshBulkBanner();
            return;
        }

        foreach (var candidateRow in _rows)
        {
            if (candidateRow.IsRelinked || candidateRow.IsSkipped)
            {
                continue;
            }

            string? fileName = Path.GetFileName(candidateRow.Item.OriginalPath);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                continue;
            }

            string candidatePath = Path.Combine(directoryPath, fileName);
            if (File.Exists(candidatePath))
            {
                _pendingBulkMatches[candidateRow] = candidatePath;
            }
        }

        RefreshBulkBanner(directoryPath);
    }

    private void RefreshBulkBanner(string? directoryPath = null)
    {
        if (_pendingBulkMatches.Count == 0)
        {
            BulkRelinkBanner.IsVisible = false;
            return;
        }

        string folderLabel = string.IsNullOrWhiteSpace(directoryPath)
            ? "nella nuova cartella"
            : $"in '{directoryPath}'";
        BulkRelinkText.Text = _pendingBulkMatches.Count == 1
            ? $"Trovato 1 altro file mancante {folderLabel}."
            : $"Trovati {_pendingBulkMatches.Count} altri file mancanti {folderLabel}.";
        BulkRelinkButton.Content = $"Ricollega tutti ({_pendingBulkMatches.Count})";
        BulkRelinkBanner.IsVisible = true;
    }

    private void UpdateSummary()
    {
        int missing = _rows.Count(r => !r.IsRelinked && !r.IsSkipped);
        int relinked = _rows.Count(r => r.IsRelinked);
        int skipped = _rows.Count(r => r.IsSkipped);

        SummaryBadgeText.Text = missing > 0
            ? $"{missing} mancanti"
            : "Pronto al caricamento";

        FooterHintText.Text = $"Ricollegati: {relinked} · Saltati: {skipped} · Ancora mancanti: {missing}";
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        var relinked = new Dictionary<string, string>(StringComparer.Ordinal);
        var skipped = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in _rows)
        {
            if (row.IsRelinked && !string.IsNullOrWhiteSpace(row.ResolvedPath))
            {
                relinked[row.SourceId] = row.ResolvedPath;
            }
            else
            {
                // Qualsiasi elemento non ricollegato viene saltato pulitamente al caricamento
                skipped.Add(row.SourceId);
            }
        }

        Close(new MissingMediaDialogResult(relinked, skipped));
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }
}
