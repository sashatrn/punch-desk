using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Microsoft.Data.Sqlite;
using PdfSharp;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class AwardsProtocolDialog : Window
{
    internal sealed record Source(string Label, string FileName, Func<AwardsGroupOrder, byte[]> Render, bool IncludesClubs = false);

    private readonly EventStore _store;
    private readonly long _eventId;
    private readonly Func<DirectoryInfo> _previewRoot;
    private readonly IReadOnlyList<Source> _sources;
    private readonly IReadOnlyList<string> _defaultGroups;
    private readonly IReadOnlyList<string> _defaultClubs;
    private readonly ObservableCollection<string> _groups;
    private readonly ObservableCollection<string> _clubs;
    private AwardsGroupOrder _saved;
    private bool _busy;

    internal AwardsProtocolDialog(EventStore store, long eventId, Func<DirectoryInfo> previewRoot,
        IReadOnlyList<Source> sources, IReadOnlyList<string> groups, IReadOnlyList<string> clubs, AwardsGroupOrder saved)
    {
        _store = store;
        _eventId = eventId;
        _previewRoot = previewRoot;
        _sources = sources;
        _defaultGroups = groups;
        _defaultClubs = clubs;
        _saved = saved;
        _groups = new(AwardsProtocol.OrderGroups(groups, name => name, saved.Groups));
        _clubs = new(AwardsProtocol.OrderGroups(clubs, name => name, saved.ClubCategories));

        InitializeComponent();
        ResultSource.ItemsSource = sources.Select(source => source.Label).ToArray();
        ResultSource.SelectedIndex = 0;
        GroupOrder.ItemsSource = _groups;
        ClubOrder.ItemsSource = _clubs;
        OrderSection.SelectedIndex = 0;
        new RowReordering(this, GroupOrder, GroupScroll, GroupDropArea, GroupInsertionLine,
            (source, target) => Move(_groups, source, target));
        new RowReordering(this, ClubOrder, ClubScroll, ClubDropArea, ClubInsertionLine,
            (source, target) => Move(_clubs, source, target));
        ResultSource.SelectionChanged += (_, _) => UpdateSource();
        OrderSection.SelectionChanged += (_, _) => UpdateButtons();
        Closing += (_, args) => args.Cancel = _busy;
        UpdateSource();
    }

    private ObservableCollection<string> CurrentOrder => OrderSection.SelectedItem == ClubTab ? _clubs : _groups;
    private IReadOnlyList<string> DefaultOrder => OrderSection.SelectedItem == ClubTab ? _defaultClubs : _defaultGroups;
    private Source CurrentSource => _sources[ResultSource.SelectedIndex];

    private void UpdateSource()
    {
        var showClubs = CurrentSource.IncludesClubs && _clubs.Count > 0;
        if (!showClubs && OrderSection.SelectedItem == ClubTab)
            OrderSection.SelectedItem = GroupTab;
        ClubTab.IsVisible = showClubs;
        UpdateButtons();
    }

    private AwardsGroupOrder Draft() => new(
        DraftOrder(_groups, _defaultGroups, _saved.Groups), DraftOrder(_clubs, _defaultClubs, _saved.ClubCategories));

    private static IReadOnlyList<string> DraftOrder(IReadOnlyList<string> current, IReadOnlyList<string> defaults,
        IReadOnlyList<string> saved)
    {
        if (current.SequenceEqual(AwardsProtocol.OrderGroups(defaults, name => name, saved)))
            return saved;
        return current.SequenceEqual(defaults) ? [] : current.ToArray();
    }

    private void UpdateButtons()
    {
        ResetOrderButton.IsEnabled = !CurrentOrder.SequenceEqual(DefaultOrder);
        var order = Draft();
        SaveOrderButton.IsEnabled = !order.Groups.SequenceEqual(_saved.Groups)
            || !order.ClubCategories.SequenceEqual(_saved.ClubCategories);
    }

    private void Move(ObservableCollection<string> order, int source, int target)
    {
        order.Move(source, target);
        SetMessage(Status, null);
        UpdateButtons();
    }

    private void ResetOrder(object? sender, RoutedEventArgs e)
    {
        CurrentOrder.Clear();
        foreach (var name in DefaultOrder)
            CurrentOrder.Add(name);
        SetMessage(Status, null);
        UpdateButtons();
    }

    private async void SaveOrder(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var order = Draft();
        await Task.Run(() => _store.SaveAwardsGroupOrder(_eventId, order));
        _saved = order;
        UpdateButtons();
        SetMessage(Status, "Порядок збережено для цього змагання.");
    });

    private async void Preview(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var source = CurrentSource;
        var pdf = await RenderAsync(source);
        var directory = _previewRoot().CreateSubdirectory(Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory.FullName, source.FileName);
        await File.WriteAllBytesAsync(path, pdf);
        using var file = await StorageProvider.TryGetFileFromPathAsync(path);
        if (file is null || !await Launcher.LaunchFileAsync(file))
            throw new IOException("Не вдалося відкрити PDF у системному переглядачі.");
    });

    private async void SavePdf(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var source = CurrentSource;
        var pdf = await RenderAsync(source);
        using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Зберегти нагородний протокол",
            SuggestedFileName = source.FileName,
            DefaultExtension = "pdf",
            FileTypeChoices =
            [
                new FilePickerFileType("PDF")
                {
                    Patterns = ["*.pdf"], MimeTypes = ["application/pdf"], AppleUniformTypeIdentifiers = ["com.adobe.pdf"]
                }
            ],
            ShowOverwritePrompt = true
        });
        if (file is null)
            return;
        await using (var output = await file.OpenWriteAsync())
        {
            if (output.CanSeek)
                output.SetLength(0);
            await output.WriteAsync(pdf);
        }
        SetMessage(Status, $"Збережено {file.Name}");
    });

    private Task<byte[]> RenderAsync(Source source)
    {
        var order = new AwardsGroupOrder(_groups.ToArray(), _clubs.ToArray());
        return Task.Run(() => source.Render(order));
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy)
            return;
        _busy = true;
        Form.IsEnabled = false;
        SetMessage(Status, null);
        SetMessage(Error, null);
        try
        {
            await action();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or RegistrationException or SqliteException or PdfSharpException or System.ComponentModel.Win32Exception)
        {
            SetMessage(Error, error.Message);
        }
        finally
        {
            _busy = false;
            Form.IsEnabled = true;
        }
    }

    private static void SetMessage(TextBlock block, string? text)
    {
        block.Text = text;
        block.IsVisible = text is not null;
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();
}
