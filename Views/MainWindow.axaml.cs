using System.ComponentModel;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.DataGridSorting;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using PunchDesk.Audio;
using PunchDesk.Data;
using PunchDesk.Reports;
using PunchDesk.SportIdent;

namespace PunchDesk.Views;

public partial class MainWindow : Window
{
    private enum Section { EmptyCompetition, Participants, Teams, Readouts, Classes, Clubs, Courses, ControlPoints, StartProtocol, Settings }

    private readonly EventStore _rootStore;
    private EventStore _store;
    private readonly (NativeMenuItem Open, NativeMenuItem Close, NativeMenuItem Remove, NativeMenuItem Recent)? _nativeCompetitionMenu;
    private Competition? _event;
    private IReadOnlyList<Course> _courses = [];
    private IReadOnlyList<RaceClass> _classes = [];
    private IReadOnlyList<ParticipantRow> _participants = [];
    private bool _dialogOpen;

    public MainWindow(EventStore store) : this(store, port => new SiSerialTransport(port), SiSerialTransport.GetPortNames)
    {
    }

    internal MainWindow(EventStore store, Func<string, ISiTransport> openSiPort, Func<string[]> getSiPorts,
        Func<int, Task<bool>>? playRentedChipPrompt = null, IReceiptPrinter? receiptPrinter = null, TimeProvider? receiptClock = null)
    {
        _store = _rootStore = store;
        _openSiPort = openSiPort;
        _getSiPorts = getSiPorts;
        _playRentedChipPrompt = playRentedChipPrompt ?? RentedChipPrompt.PlayAsync;
        _receiptPrinter = receiptPrinter ?? new CupsReceiptPrinter();
        _receiptClock = receiptClock ?? TimeProvider.System;
        InitializeComponent();
        InitializeDirectoryEditing();
        StagePicker.SelectionChanged += StageSelected;
        InitializeReaderPreferences();
        InitializeReceiptPrinting();
        InitializeSiReader();
        GridColumnLayout.Attach(this, ParticipantsGrid, store, "participants");
        GridColumnLayout.Attach(this, ReadoutsGrid, store, "readouts");
        GridColumnLayout.Attach(this, ClassesGrid, store, "classes");
        GridColumnLayout.Attach(this, RogaineTeamsGrid, store, "rogaine-teams");
        GridColumnLayout.Attach(this, RelayTeamsGrid, store, "relay-teams");
        GridColumnLayout.Attach(this, CoursesGrid, store, "courses");
        GridColumnLayout.Attach(this, StartProtocolGrid, store, "start-protocol");
        GridColumnLayout.Attach(this, ClubsGrid, store, "clubs");
        GridColumnLayout.Attach(this, ControlPointsGrid, store, "control-points");
        ParticipantReadoutDetails.RememberColumnLayout(this, store, "participant-punch-comparison");
        JournalReadoutDetails.RememberColumnLayout(this, store, "journal-punch-comparison");
        JournalTeamDetails.RememberColumnLayout(this, store);
        if (OperatingSystem.IsMacOS())
        {
            _nativeCompetitionMenu = InstallNativeMenus();
            CompetitionMenuBar.IsVisible = false;
        }

        AddHandler(KeyDownEvent, OnPasteShortcut, RoutingStrategies.Tunnel);
        ParticipantSearch.TextChanged += (_, _) => ApplyParticipantFilters();
        WithoutChip.IsCheckedChanged += (_, _) => ApplyParticipantFilters();
        StartProtocolSearch.TextChanged += (_, _) => ApplyStartProtocolFilters();
        WithoutStartTime.IsCheckedChanged += (_, _) => ApplyStartProtocolFilters();
        ParticipantReadoutToggle.IsCheckedChanged += (_, _) => RefreshParticipantReadouts();
        JournalReadoutToggle.IsCheckedChanged += (_, _) => UpdateJournalReadoutPanel();
        ReadoutSearch.TextChanged += (_, _) => ApplyReadoutFilters();
        UnlinkedReadoutsOnly.IsCheckedChanged += (_, _) => ApplyReadoutFilters();
        ShowDeletedReadouts.IsCheckedChanged += (_, _) => ApplyReadoutFilters();
        _readoutSimulationTimer.Tick += SimulationTick;
        Closed += (_, _) => EndReadoutSimulation();
        Closed += async (_, _) => await CloseLiveResults();
        SetNavigationMode(_store.GetNavigationCollapsed());

        var recent = _store.GetRecentCompetitions();
        var competition = recent.FirstOrDefault() ?? _store.GetCompetitions().FirstOrDefault();
        if (competition is null)
            RefreshCompetitionMenu();
        else
            OpenCompetition(competition);
    }

    private (NativeMenuItem Open, NativeMenuItem Close, NativeMenuItem Remove, NativeMenuItem Recent) InstallNativeMenus()
    {
        var create = new NativeMenuItem("Нове змагання…");
        var createTest = new NativeMenuItem("Створити тестове змагання…");
        var open = new NativeMenuItem();
        var close = new NativeMenuItem("Закрити змагання");
        var addStage = new NativeMenuItem("Додати етап…");
        _nativeAddStage = addStage;
        var pdfAppearance = new NativeMenuItem("Оформлення PDF…");
        _nativePdfAppearance = pdfAppearance;
        var remove = new NativeMenuItem("Видалити поточне змагання…");
        var trash = new NativeMenuItem("Кошик змагань…");
        var recent = new NativeMenuItem("Недавні");
        create.Click += async (_, _) => await CreateCompetitionAsync();
        createTest.Click += async (_, _) => await CreateCompetitionAsync(isTest: true);
        open.Click += async (_, _) => await ChooseCompetitionAsync();
        close.Click += (_, _) => CloseCurrentCompetition();
        addStage.Click += async (_, _) => await AddStageAsync();
        pdfAppearance.Click += async (_, _) => await EditPdfAppearance();
        remove.Click += async (_, _) => await TrashCurrentCompetition();
        trash.Click += async (_, _) => await ShowCompetitionTrash();

        NativeMenu.SetMenu(this, new NativeMenu
        {
            new NativeMenuItem("Змагання")
            {
                Menu = new NativeMenu
                {
                    create, createTest, open, close, addStage, pdfAppearance,
                    new NativeMenuItemSeparator(), remove, trash, new NativeMenuItemSeparator(), recent
                }
            },
            CreateNativeResultsMenu(),
            CreateNativeTestingMenu()
        });
        return (open, close, remove, recent);
    }

    private void RefreshCompetitionMenu()
    {
        var hasCompetitions = _store.GetCompetitions().Count > 0;
        var hasOpenCompetition = _event is not null;
        PdfAppearanceMenu.IsEnabled = hasOpenCompetition;
        if (_nativePdfAppearance is { } pdfAppearance)
            pdfAppearance.IsEnabled = hasOpenCompetition;
        var canAddStage = _event is { Rogaine: null, IsRelay: false };
        AddStageMenu.IsEnabled = canAddStage;
        if (_nativeAddStage is { } addStage)
            addStage.IsEnabled = canAddStage;
        UpdateResultsMenu(hasOpenCompetition);
        var openHeader = hasOpenCompetition ? "Відкрити інше…" : "Відкрити змагання…";
        var recent = _store.GetRecentCompetitions();
        OpenCompetitionButton.IsEnabled = hasCompetitions;

        if (_nativeCompetitionMenu is { } native)
        {
            native.Open.IsEnabled = hasCompetitions;
            native.Open.Header = openHeader;
            native.Close.IsEnabled = hasOpenCompetition;
            native.Remove.IsEnabled = hasOpenCompetition;
            native.Recent.IsEnabled = recent.Count > 0;
            if (recent.Count == 0)
            {
                native.Recent.Menu = null;
                return;
            }

            var recentMenu = native.Recent.Menu ??= new NativeMenu();
            recentMenu.Items.Clear();
            foreach (var competition in recent)
            {
                var item = new NativeMenuItem(RecentCompetitionHeader(competition));
                item.Click += (_, _) => OpenCompetition(competition);
                recentMenu.Add(item);
            }
            return;
        }

        OpenCompetitionMenu.IsEnabled = hasCompetitions;
        OpenCompetitionMenu.Header = openHeader;
        CloseCompetitionMenu.IsEnabled = hasOpenCompetition;
        TrashCompetitionMenu.IsEnabled = hasOpenCompetition;
        RecentCompetitionsMenu.Items.Clear();
        foreach (var competition in recent)
        {
            var item = new MenuItem { Header = RecentCompetitionHeader(competition) };
            item.Click += (_, _) => OpenCompetition(competition);
            RecentCompetitionsMenu.Items.Add(item);
        }
        RecentCompetitionsMenu.IsEnabled = recent.Count > 0;
    }

    private static string RecentCompetitionHeader(Competition competition) => $"{competition.DisplayName} · {competition.DisplayDate}";

    private async void ShowAbout(object? sender, RoutedEventArgs e) => await ShowAboutAsync();

    internal Task ShowAboutAsync() => ShowRegistrationDialog(() => new AboutDialog().ShowDialog(this));

    private async void ChooseCompetition(object? sender, RoutedEventArgs e) => await ChooseCompetitionAsync();

    private Task ChooseCompetitionAsync() =>
        ShowRegistrationDialog(async () =>
        {
            var dialog = new CompetitionPickerDialog(_store.GetCompetitions(), _event?.Id);
            if (await dialog.ShowDialog<Competition?>(this) is { } selection)
                OpenCompetition(selection);
        });

    private void OpenCompetition(Competition competition)
    {
        if (_event?.Id == competition.Id)
            return;

        if (Run(() =>
        {
            var stages = _rootStore.GetStages(competition.Id);
            var dayStore = _rootStore.ForStage(stages[0]);
            var courses = dayStore.GetCourses(competition.Id);
            var classes = dayStore.GetClasses(competition.Id);
            var participants = dayStore.GetParticipants(competition.Id);
            var availability = dayStore.GetSimulationAvailability(competition.Id);
            _store.RememberCompetition(competition.Id);

            SetStageContext(stages, stages[0], dayStore);
            _event = competition;
            _participants = participants;
            ParticipantsGrid.SelectedIndex = -1;
            ResetReadouts(availability.HasReadouts, availability.HasSimulatedReadouts);
            CoursesGrid.SelectedIndex = -1;
            ClassesGrid.SelectedIndex = -1;
            CourseImportFeedback.IsVisible = false;
            ParticipantSearch.Clear();
            WithoutChip.IsChecked = false;
            ResetStartProtocol();
            Title = $"{competition.DisplayName} — Відмітка";
            UpdateSetup(courses, classes);
            ApplyParticipantFilters();
            ShowSection(classes.Count > 0 ? Section.Participants : courses.Count > 0 ? Section.Classes : Section.Courses);
        }))
            Run(RefreshCompetitionMenu);
    }

    private void CloseCompetition(object? sender, RoutedEventArgs e) => CloseCurrentCompetition();

    private void CloseCurrentCompetition()
    {
        _event = null;
        SetStageContext([], null, _rootStore);
        ResetSiTarget();
        ResetReadouts();
        ResetStartProtocol();
        Title = "Відмітка";
        ShowSection(SettingsPage.IsVisible ? Section.Settings : Section.EmptyCompetition);
        Run(RefreshCompetitionMenu);
    }

    private void ShowParticipants(object? sender, RoutedEventArgs e)
    {
        ShowSection(Section.Participants);
        RefreshParticipantReadouts();
    }

    private void ShowReadouts(object? sender, RoutedEventArgs e)
    {
        ShowSection(Section.Readouts);
        if (_event is { } competition)
            Run(() => RefreshJournal(competition.Id));
    }

    private void ShowClasses(object? sender, RoutedEventArgs e) => ShowSection(Section.Classes);

    private void ShowCourses(object? sender, RoutedEventArgs e) => ShowSection(Section.Courses);

    private void ShowEmptyCompetition(object? sender, RoutedEventArgs e) => ShowSection(Section.EmptyCompetition);

    private void ShowSection(Section section)
    {
        var hasCompetition = _event is not null;
        SettingsPage.IsVisible = section == Section.Settings;
        EmptyEvent.IsVisible = !hasCompetition && !SettingsPage.IsVisible;
        Workspace.IsVisible = hasCompetition && !SettingsPage.IsVisible;
        CompetitionNavigation.IsVisible = hasCompetition;
        EmptyCompetitionNav.IsVisible = !hasCompetition;
        ParticipantsPage.IsVisible = section == Section.Participants;
        var teamRogaine = _event?.HasTeams == true;
        ParticipantsGrid.Columns.First(column => Equals(column.ColumnKey, "start-number")).IsVisible = hasCompetition && !teamRogaine;
        ParticipantsGrid.Columns.First(column => Equals(column.ColumnKey, "team")).IsVisible = teamRogaine;
        ParticipantsGrid.Columns.First(column => Equals(column.ColumnKey, "club")).Header = teamRogaine ? "Клуб" : "Клуб / команда";
        TeamRogaineNav.IsVisible = teamRogaine;
        StartProtocolNav.IsVisible = hasCompetition && !teamRogaine;
        TeamRogainePage.IsVisible = section == Section.Teams && _event?.IsTeamRogaine == true;
        RelayTeamsPage.IsVisible = section == Section.Teams && _event?.IsRelay == true;
        ReadoutsPage.IsVisible = section == Section.Readouts;
        ClassesPage.IsVisible = section == Section.Classes;
        ClubsPage.IsVisible = section == Section.Clubs;
        CoursesPage.IsVisible = section == Section.Courses;
        ControlPointsPage.IsVisible = section == Section.ControlPoints;
        StartProtocolPage.IsVisible = section == Section.StartProtocol;
        ParticipantsNav.Classes.Set("active", ParticipantsPage.IsVisible);
        TeamRogaineNav.Classes.Set("active", section == Section.Teams);
        ReadoutsNav.Classes.Set("active", ReadoutsPage.IsVisible);
        ClassesNav.Classes.Set("active", ClassesPage.IsVisible);
        ClubsNav.Classes.Set("active", ClubsPage.IsVisible);
        CoursesNav.Classes.Set("active", CoursesPage.IsVisible);
        ControlPointsNav.Classes.Set("active", ControlPointsPage.IsVisible);
        StartProtocolNav.Classes.Set("active", StartProtocolPage.IsVisible);
        EmptyCompetitionNav.Classes.Set("active", EmptyEvent.IsVisible);
        SettingsNav.Classes.Set("active", SettingsPage.IsVisible);
        if (IsChipAssignment)
            ResetSiTarget();
        else
            UpdateSiStrip();
    }

    private void ToggleNavigationMode(object? sender, RoutedEventArgs e)
    {
        var collapsed = !Classes.Contains("compact-nav");
        if (Run(() => _store.SetNavigationCollapsed(collapsed)))
            SetNavigationMode(collapsed);
    }

    private void SetNavigationMode(bool collapsed)
    {
        Classes.Set("compact-nav", collapsed);
        Sidebar.Width = collapsed ? 60 : 184;
        var label = collapsed ? "Розгорнути панель" : "Згорнути панель";
        ToolTip.SetTip(ToggleNavigation, label);
        AutomationProperties.SetName(ToggleNavigation, label);
    }

    private void RefreshParticipants(long eventId, long? select = null)
    {
        _participants = _store.GetParticipants(eventId);
        ApplyParticipantFilters(select);
        RefreshClassList();
    }

    private void ApplyParticipantFilters(long? select = null)
    {
        var terms = SearchTerms(ParticipantSearch.Text);
        var withoutChip = WithoutChip.IsChecked == true;
        var visible = _participants.Where(row =>
            (!withoutChip || string.IsNullOrWhiteSpace(row.Chip)) &&
            MatchesParticipantSearch(terms, row.FamilyName, row.GivenName, row.Chip)).ToArray();
        var selectedId = select ?? (ParticipantsGrid.SelectedItem as ParticipantRow)?.Id;
        ParticipantsGrid.ItemsSource = visible;
        if (visible.FirstOrDefault(participant => participant.Id == selectedId) is { } selected)
            ParticipantsGrid.SelectedItem = selected;
        ParticipantCount.Text = terms.Length > 0 || withoutChip
            ? $"Показано {visible.Length} з {_participants.Count}" : $"Учасників: {_participants.Count}";
    }

    private void SortParticipants(object? sender, DataGridColumnEventArgs e)
    {
        if (e.Column.SortMemberPath == nameof(ParticipantRow.Chip))
            SortNullableColumn(ParticipantsGrid, e, (ParticipantRow row) => EventStore.ParseChip(row.Chip));
        else if (e.Column.SortMemberPath == nameof(ParticipantRow.StartNumber))
            SortNullableColumn(ParticipantsGrid, e, (ParticipantRow row) => EventStore.ParsePositiveNumber(row.StartNumber));
    }

    private static void SortNullableColumn<TRow, TValue>(DataGrid grid, DataGridColumnEventArgs e, Func<TRow, TValue?> value)
        where TRow : class where TValue : struct
    {
        e.Handled = true;
        var descending = e.Column.SortDirection == ListSortDirection.Ascending;
        var direction = descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        var comparer = Comparer<TRow>.Create((left, right) =>
        {
            var first = left is null ? null : value(left);
            var second = right is null ? null : value(right);
            if (first is { } firstValue && second is { } secondValue)
                return Comparer<TValue>.Default.Compare(firstValue, secondValue);

            // The grid reverses the comparison for descending order, including the empty values.
            return descending ? first.HasValue.CompareTo(second.HasValue) : second.HasValue.CompareTo(first.HasValue);
        });
        grid.SortingModel.Apply([new SortingDescriptor(e.Column.ColumnKey, direction, e.Column.SortMemberPath, comparer)]);
    }

    private static string[] SearchTerms(string? query) =>
        query?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static bool MatchesParticipantSearch(string[] terms, string? name, string? givenName = null, string? chip = null)
    {
        foreach (var term in terms)
        {
            if (name?.Contains(term, StringComparison.OrdinalIgnoreCase) != true &&
                givenName?.Contains(term, StringComparison.OrdinalIgnoreCase) != true &&
                chip?.Contains(term, StringComparison.Ordinal) != true)
                return false;
        }

        return true;
    }

    private async void CreateCompetition(object? sender, RoutedEventArgs e) => await CreateCompetitionAsync();

    private async void CreateTestCompetition(object? sender, RoutedEventArgs e) => await CreateCompetitionAsync(isTest: true);

    private Task CreateCompetitionAsync(bool isTest = false) =>
        ShowRegistrationDialog(async () =>
        {
            var dialog = new CompetitionDialog(_store, isTest);
            var id = await dialog.ShowDialog<long?>(this);
            if (id.HasValue && _store.GetCompetitions().FirstOrDefault(item => item.Id == id.Value) is { } competition)
                OpenCompetition(competition);
        });

    private async void CreateParticipant(object? sender, RoutedEventArgs e) => await OpenParticipantDialog();

    private async void EditParticipant(object? sender, RoutedEventArgs e)
    {
        if (ParticipantsGrid.SelectedItem is ParticipantRow participant)
            await OpenParticipantDialog(participant.Id);
    }

    private Task OpenParticipantDialog(long? participantId = null)
    {
        if (_event is not { } race || _classes.Count == 0)
            return Task.CompletedTask;

        return ShowRegistrationDialog(async () =>
        {
            var participant = participantId is { } id
                ? _store.GetParticipants(race.Id).FirstOrDefault(row => row.Id == id)
                    ?? throw new RegistrationException("Вибраного учасника вже немає у змаганні.")
                : null;
            var dialog = new ParticipantDialog(_store, race.Id, _classes, participant, race.HasTeams);
            _siParticipantDialog = dialog;
            dialog.SetChipReaderAvailable(_readerConnected && !IsChipAssignment);
            dialog.CaptureChanged += ResetSiTarget;
            try
            {
                if (await dialog.ShowDialog<bool>(this) && _event?.Id == race.Id)
                    RefreshParticipants(race.Id, participantId);
            }
            finally
            {
                dialog.CaptureChanged -= ResetSiTarget;
                _siParticipantDialog = null;
                ResetSiTarget();
            }
        });
    }

    private async void PasteParticipants(object? sender, RoutedEventArgs e) => await PasteFromClipboard();

    private void CopyParticipantTeam(object? sender, DataGridRowClipboardEventArgs e)
    {
        if (_event?.HasTeams != true)
            return;

        var cells = e.ClipboardRowContent;
        for (var index = 0; index < cells.Count; index++)
        {
            var column = cells[index].Column;
            if (!Equals(column.ColumnKey, "team"))
                continue;
            var number = e.IsColumnHeadersRow ? ClipboardTable.TeamNumberHeader
                : (e.Item as ParticipantRow)?.TeamNumber?.ToString(CultureInfo.InvariantCulture) ?? "";
            cells.Insert(index + 1, new DataGridClipboardCellContent(e.Item, column, number));
            if (_event.IsRelay)
            {
                var leg = e.IsColumnHeadersRow ? "Етап" : (e.Item as ParticipantRow)?.RelayLeg?.ToString(CultureInfo.InvariantCulture) ?? "";
                cells.Insert(index + 2, new DataGridClipboardCellContent(e.Item, column, leg));
            }
            break;
        }
    }

    private async void OnPasteShortcut(object? sender, KeyEventArgs e)
    {
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (_event is null || !ParticipantsPage.IsVisible || e.Key != Key.V || e.KeyModifiers != modifier ||
            e.Source is TextBox)
            return;

        e.Handled = true;
        await PasteFromClipboard();
    }

    private async Task PasteFromClipboard()
    {
        if (_event is not { } race || _classes.Count == 0)
            return;

        await ShowRegistrationDialog(async () =>
        {
            var text = Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
            if (_event?.Id != race.Id)
                return;

            if (string.IsNullOrWhiteSpace(text))
                throw new RegistrationException("У буфері обміну немає тексту. Скопіюйте клітинки з Excel або Google Sheets.");

            var dialog = new ImportDialog(_store, race, ClipboardTable.Parse(text));
            if (await dialog.ShowDialog<bool>(this) && _event?.Id == race.Id)
                RefreshParticipants(race.Id);
        });
    }

    private void ToggleParticipantChipRental(object? sender, RoutedEventArgs e)
    {
        if (_event is not { } race || sender is not CheckBox { DataContext: ParticipantRow row } checkBox)
            return;

        var isChipRented = checkBox.IsChecked == true;
        if (!Run(() => _store.SetParticipantChipRental(race.Id, row.Id, isChipRented)))
        {
            checkBox.SetCurrentValue(CheckBox.IsCheckedProperty, row.IsChipRented);
            return;
        }

        row.IsChipRented = isChipRented;
        var view = ParticipantsGrid.CollectionView;
        if (view is DataGridCollectionView { IsEditingItem: false, IsAddingNew: false }
            && ParticipantsGrid.Columns.Any(column => column.SortMemberPath == nameof(ParticipantRow.IsChipRented)
                && column.SortDirection.HasValue))
            view.Refresh();
    }

    private void ParticipantEdited(object? sender, DataGridCellEditEndedEventArgs e)
    {
        if (_event is not { } race || e.EditAction != DataGridEditAction.Commit || e.Row.DataContext is not ParticipantRow row)
            return;

        var saved = Run(() => _store.UpdateParticipant(race.Id, row));
        Dispatcher.UIThread.Post(() =>
        {
            if (_event?.Id != race.Id)
                return;

            try
            {
                RefreshParticipants(race.Id, row.Id);
            }
            catch (SqliteException error)
            {
                if (saved)
                    ShowError($"Зміну збережено, але таблицю не вдалося оновити. {error.Message}");
            }
        });
    }

    private bool Run(Action action)
    {
        try
        {
            ShowError(null);
            action();
            return true;
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            ShowError(error.Message);
            return false;
        }
    }

    private async Task ShowRegistrationDialog(Func<Task> action)
    {
        if (_dialogOpen)
            return;

        _dialogOpen = true;
        try
        {
            ShowError(null);
            await action();
        }
        catch (Exception error) when (error is RegistrationException or SqliteException)
        {
            ShowError(error.Message);
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private void ShowError(string? message)
    {
        Status.Text = message ?? "";
        Status.IsVisible = message is not null;
    }
}
