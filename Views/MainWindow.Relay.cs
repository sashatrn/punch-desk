using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PunchDesk.Data;
using PunchDesk.Reports;

namespace PunchDesk.Views;

public partial class MainWindow
{
    private void RefreshRelayTeams(long eventId, long? selectedId = null)
    {
        selectedId ??= (RelayTeamsGrid.SelectedItem as RelayTeam)?.Id;
        var teams = _store.GetRelayTeams(eventId);
        RelayTeamsGrid.ItemsSource = teams;
        if (teams.FirstOrDefault(team => team.Id == selectedId) is { } selected)
            RelayTeamsGrid.SelectedItem = selected;
        else
            RelayTeamsGrid.SelectedIndex = -1;
        RelayTeamsEmpty.IsVisible = teams.Count == 0;
        RelayMapsPdfButton.IsVisible = _store.GetRelayCourseReservations(eventId).Count > 0;
    }

    private void RelayTeamSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        EditRelayTeamButton.IsEnabled = DeleteRelayTeamButton.IsEnabled = RelayTeamsGrid.SelectedItem is RelayTeam;

    private async void ExportRelayStart(object? sender, RoutedEventArgs e) => await ExportRelayProtocol(maps: false);

    private async void ExportRelayMaps(object? sender, RoutedEventArgs e) => await ExportRelayProtocol(maps: true);

    private Task ExportRelayProtocol(bool maps) => ShowRegistrationDialog(async () =>
    {
        if (_event is not { IsRelay: true } competition)
            return;
        var store = _store;
        if (!maps && store.GetRelayTeams(competition.Id).Count == 0)
            throw new RegistrationException("Додайте хоча б одну команду до стартового протоколу.");
        using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = maps ? "Зберегти відомість видачі карт" : "Зберегти стартовий протокол естафети",
            SuggestedFileName = $"{(maps ? "Відомість видачі карт" : "Стартовий протокол естафети")} {StageDateFileLabel(competition)}.pdf",
            DefaultExtension = "pdf",
            FileTypeChoices = [new FilePickerFileType("PDF") { Patterns = ["*.pdf"], MimeTypes = ["application/pdf"] }],
            ShowOverwritePrompt = true
        });
        if (file is null || _event?.Id != competition.Id)
            return;
        try
        {
            var pdf = await Task.Run(() =>
            {
                var appearance = store.GetPdfAppearance(competition.Id);
                if (maps)
                {
                    var list = store.GetRelayMapList(competition.Id);
                    return RelayMapListPdf.Create(list.Competition, list.Groups, list.Reservations, list.Courses, appearance);
                }
                var snapshot = store.GetRelaySnapshot(competition.Id)
                    ?? throw new RegistrationException("Естафета вже недоступна.");
                var chips = store.GetParticipants(competition.Id).ToDictionary(row => row.Id, row => row.Chip);
                return RelayStartPdf.Create(snapshot, chips, appearance);
            });
            await using var output = await file.OpenWriteAsync();
            if (output.CanSeek)
                output.SetLength(0);
            await output.WriteAsync(pdf);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowError($"Не вдалося зберегти PDF. {error.Message}");
        }
    });

    private async void ConfigureRelayGroup(object? sender, RoutedEventArgs e) => await ShowRegistrationDialog(async () =>
    {
        if (_event is not { IsRelay: true } competition)
            return;
        var groups = _store.GetRelayGroups(competition.Id);
        if (groups.Count == 0 || _courses.Count == 0)
            throw new RegistrationException("Спочатку додайте групи й дистанції.");
        var groupNames = groups.Select(group => group.Name).ToArray();
        var groupPicker = RelayEditorDialog.Picker(groupNames, "Група");
        var start = RelayEditorDialog.Input("Спільний старт групи", "ГГ:ХХ");
        var legs = new StackPanel { Spacing = 8 };
        var selectors = new List<ComboBox>();
        var courseNames = _courses.Select(course => course.DisplayName).ToArray();
        var add = new Button { Content = "Додати етап" };
        var remove = new Button { Content = "Прибрати останній етап" };
        var editor = new RelayEditorDialog("Етапи групи", () =>
        {
            TimeOnly? time = null;
            if (!string.IsNullOrWhiteSpace(start.Text))
            {
                if (!StartDraw.TryParseTime(start.Text, out var parsed))
                    throw new RegistrationException("Введіть час старту у форматі ГГ:ХХ або ГГ:ХХ:СС.");
                time = parsed;
            }
            if (selectors.Any(picker => picker.SelectedIndex < 0))
                throw new RegistrationException("Виберіть дистанцію для кожного етапу.");
            _store.SaveRelayGroup(competition.Id, groups[groupPicker.SelectedIndex].Id, time,
                selectors.Select(picker => _courses[picker.SelectedIndex].Id).ToArray());
            return 0;
        });
        editor.Fields.Children.AddRange([RelayEditorDialog.Field("Група", groupPicker), RelayEditorDialog.Field("Спільний старт", start),
            legs, new WrapPanel { ItemSpacing = 8, Children = { add, remove } }]);
        groupPicker.SelectionChanged += (_, _) =>
        {
            var group = groups[groupPicker.SelectedIndex];
            var defaultCourse = _classes.Single(item => item.Id == group.Id).CourseId;
            start.Text = group.StartLabel;
            legs.Children.Clear();
            selectors.Clear();
            foreach (var courseId in group.LegCount == 0 ? new[] { defaultCourse, defaultCourse, defaultCourse } : group.CourseIds)
                AddLeg(courseId);
        };
        groupPicker.SelectedIndex = 0;
        add.Click += (_, _) => AddLeg(null);
        remove.Click += (_, _) =>
        {
            legs.Children.RemoveAt(legs.Children.Count - 1);
            selectors.RemoveAt(selectors.Count - 1);
            remove.IsEnabled = selectors.Count > 2;
        };
        if (await editor.ShowDialog<long?>(this) is not null)
            RefreshRelayTeams(competition.Id);

        void AddLeg(long? courseId)
        {
            var label = $"Етап {selectors.Count + 1}";
            var picker = RelayEditorDialog.Picker(courseNames, label);
            picker.SelectedIndex = Array.FindIndex(_courses.ToArray(), course => course.Id == courseId);
            selectors.Add(picker);
            legs.Children.Add(RelayEditorDialog.Field(label, picker));
            remove.IsEnabled = selectors.Count > 2;
        }
    });

    private async void AddRelayTeam(object? sender, RoutedEventArgs e) => await EditRelayTeamAsync(null);

    private async void EditRelayTeam(object? sender, RoutedEventArgs e)
    {
        if (RelayTeamsGrid.SelectedItem is RelayTeam team)
            await EditRelayTeamAsync(team);
    }

    private Task EditRelayTeamAsync(RelayTeam? team) => ShowRegistrationDialog(async () =>
    {
        if (_event is not { IsRelay: true } competition)
            return;
        var groups = _store.GetRelayGroups(competition.Id).Where(group => group.LegCount > 0).ToArray();
        if (groups.Length == 0)
            throw new RegistrationException("Спочатку налаштуйте етапи групи.");
        var teams = _store.GetRelayTeams(competition.Id);
        var reservations = _store.GetRelayCourseReservations(competition.Id).ToDictionary(item => item.Bib);
        var forkedGroups = reservations.Values.Select(item => item.GroupId).ToHashSet();
        var courses = _courses.ToDictionary(course => course.Id);
        var used = teams.Where(existing => existing.Id != team?.Id).SelectMany(existing => existing.Members)
            .Select(member => member.ParticipantId).ToHashSet();
        var archived = _store.GetArchivedParticipants(competition.Id)
            .Where(row => team?.Members.Any(member => member.ParticipantId == row.Id) == true);
        var participants = _participants.Concat(archived).Where(row => !used.Contains(row.Id)).ToArray();
        var groupPicker = RelayEditorDialog.Picker(groups.Select(group => group.Name).ToArray(), "Група");
        var number = RelayEditorDialog.Input("№ команди");
        var registeredNumbers = teams.Select(existing => existing.Number).ToHashSet();
        var next = reservations.Keys.Where(bib => !registeredNumbers.Contains(bib)).Select(bib => (int?)bib).Min() ?? 1;
        while (registeredNumbers.Contains(next))
            next++;
        number.Text = (team?.Number ?? next).ToString(CultureInfo.InvariantCulture);
        var name = RelayEditorDialog.Input("Назва команди");
        name.Text = team?.Name;
        var roster = new StackPanel { Spacing = 8 };
        var selectors = new List<ComboBox>();
        var labels = new List<TextBlock>();
        ParticipantRow[] eligible = [];
        var editor = new RelayEditorDialog(team is null ? "Нова команда" : "Редагування команди", () =>
        {
            var bib = EventStore.ParsePositiveNumber(number.Text) ?? throw new RegistrationException("Введіть додатний номер команди.");
            var members = selectors.Select((picker, index) => (Leg: index + 1, Choice: picker.SelectedIndex))
                .Where(entry => entry.Choice > 0).ToDictionary(entry => entry.Leg, entry => eligible[entry.Choice - 1].Id);
            return _store.SaveRelayTeam(competition.Id, team?.Id, bib, name.Text ?? "", groups[groupPicker.SelectedIndex].Id, members);
        });
        editor.Fields.Children.AddRange([RelayEditorDialog.Field("№ команди", number), RelayEditorDialog.Field("Назва команди", name),
            RelayEditorDialog.Field("Група", groupPicker), roster]);
        groupPicker.SelectionChanged += (_, _) =>
        {
            var group = groups[groupPicker.SelectedIndex];
            eligible = participants.Where(row => row.ClassName == group.Name).OrderBy(row => row.FamilyName).ThenBy(row => row.GivenName).ToArray();
            var names = new[] { "—" }.Concat(eligible.Select(row => $"{row.FamilyName} {row.GivenName} · {row.Chip}")).ToArray();
            roster.Children.Clear();
            selectors.Clear();
            labels.Clear();
            for (var leg = 1; leg <= group.LegCount; leg++)
            {
                var picker = RelayEditorDialog.Picker(names, $"Етап {leg}");
                var previous = team?.Members.FirstOrDefault(member => member.Leg == leg)?.ParticipantId;
                picker.SelectedIndex = Array.FindIndex(eligible, row => row.Id == previous) + 1;
                selectors.Add(picker);
                var field = RelayEditorDialog.Field($"Етап {leg}", picker);
                labels.Add((TextBlock)field.Children[0]);
                roster.Children.Add(field);
            }
            UpdateLegLabels();
        };
        number.TextChanged += (_, _) =>
        {
            if (team is null && CurrentReservation() is { } reserved && groupPicker.SelectedIndex >= 0 && groups[groupPicker.SelectedIndex].Id != reserved.GroupId)
                groupPicker.SelectedIndex = Array.FindIndex(groups, group => group.Id == reserved.GroupId);
            UpdateLegLabels();
        };
        var initialGroup = team?.GroupId ?? reservations.GetValueOrDefault(next)?.GroupId ?? groups[0].Id;
        groupPicker.SelectedIndex = Array.FindIndex(groups, group => group.Id == initialGroup);
        if (await editor.ShowDialog<long?>(this) is long id)
        {
            RefreshParticipants(competition.Id);
            RefreshRelayTeams(competition.Id, id);
        }

        RelayCourseReservation? CurrentReservation() => EventStore.ParsePositiveNumber(number.Text) is int bib
            ? reservations.GetValueOrDefault(bib) : null;

        void UpdateLegLabels()
        {
            if (groupPicker.SelectedIndex < 0)
                return;
            var group = groups[groupPicker.SelectedIndex];
            var route = CurrentReservation();
            var courseIds = route?.GroupId == group.Id ? route.CourseIds : forkedGroups.Contains(group.Id) ? null : group.CourseIds;
            for (var index = 0; index < labels.Count; index++)
                labels[index].Text = $"Етап {index + 1} · {(courseIds is null ? "Варіант не призначено" : courses[courseIds[index]].Name)}";
        }
    });

    private async void DeleteRelayTeam(object? sender, RoutedEventArgs e) => await ShowRegistrationDialog(async () =>
    {
        if (_event is not { IsRelay: true } competition || RelayTeamsGrid.SelectedItem is not RelayTeam team)
            return;
        if (!await new ReadoutConfirmationDialog("Видалити команду", $"Видалити команду «{team.Name}»?", "Видалити").ShowDialog<bool>(this))
            return;
        _store.DeleteRelayTeam(competition.Id, team.Id);
        RefreshParticipants(competition.Id);
        RefreshRelayTeams(competition.Id);
    });
}
