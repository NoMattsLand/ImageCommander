using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using ImageCommander.Logic.Recognition;

namespace ImageCommander.UI.ViewModels;

/// <summary>Someone often on the same pictures; a click shows the pictures with both.</summary>
public sealed class CompanionViewModel(Companion companion, ICommand show)
{
    public string Name => companion.Name;
    public string Count => companion.Pictures.ToString("N0");
    public ICommand ShowCommand { get; } = show;
    public string ToolTip => $"Die {companion.Pictures:N0} Bilder mit beiden zeigen";
}

/// <summary>A person's face of one year, with their age then if the birthday is known.</summary>
public sealed class TimelineEntryViewModel(TimelineFace face, DateOnly? birthday, string root)
{
    public ImageSource? Thumbnail { get; } = PeopleViewModel.ToImage(face.Thumbnail);
    public string Year => face.Year.ToString(CultureInfo.InvariantCulture);
    public string Age => birthday is { } b && PhotoIndex.AgeOn(b, face.Taken) is { } age ? $"{age} J." : "";
    public string ToolTip => $"{face.Taken:dd.MM.yyyy}  ·  {face.Pictures:N0} Bilder in {face.Year}  ·  {face.RelativePath}";
    public ICommand OpenCommand { get; } = new RelayCommand(() =>
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(root, face.RelativePath)) { UseShellExecute = true }); }
        catch { }
    });
}

/// <summary>Personen: birthday, "oft zusammen mit" and the timeline of the person shown.</summary>
public sealed partial class PeopleViewModel
{
    private int _profileVersion;

    public ObservableCollection<CompanionViewModel> Companions { get; } = new();
    public ObservableCollection<TimelineEntryViewModel> Timeline { get; } = new();

    public bool HasCompanions => Companions.Count > 0;
    public bool HasTimeline => Timeline.Count > 0;

    private string _birthdayText = "";
    /// <summary>The person's birthday as typed (dd.MM.yyyy); saved on Enter or when leaving the box.</summary>
    public string BirthdayText { get => _birthdayText; set => Set(ref _birthdayText, value); }

    private string _birthdayNote = "";
    public string BirthdayNote { get => _birthdayNote; private set => Set(ref _birthdayNote, value); }

    private ICommand? _saveBirthdayCommand;
    public ICommand SaveBirthdayCommand => _saveBirthdayCommand ??= new RelayCommand(() => _ = SaveBirthdayAsync(), () => Current?.IsPerson == true);

    private async Task LoadProfileAsync()
    {
        var version = ++_profileVersion;
        var entry = Current;
        var db = DatabasePath;
        Companions.Clear();
        Timeline.Clear();
        BirthdayText = "";
        BirthdayNote = "";
        if (entry is not { IsPerson: true } || !File.Exists(db))
        {
            OnPropertyChanged(nameof(HasCompanions));
            OnPropertyChanged(nameof(HasTimeline));
            return;
        }
        try
        {
            var (birthday, companions, timeline) = await Task.Run(() =>
            {
                var index = new PhotoIndex(db);
                return (index.Birthday(entry.Id), index.Companions(entry.Id), index.Timeline(entry.Id));
            });
            if (version != _profileVersion) return;
            BirthdayText = birthday is { } b ? b.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) : "";
            UpdateBirthdayNote(birthday);
            var root = _main.DestinationRoot;
            foreach (var c in companions)
            {
                var other = c;
                Companions.Add(new CompanionViewModel(c, new RelayCommand(() =>
                {
                    _main.Recognition.ShowPersons(entry.Id, entry.Name, other.PersonId, other.Name);
                    _main.ShowRecognition();
                })));
            }
            foreach (var t in timeline) Timeline.Add(new TimelineEntryViewModel(t, birthday, root));
        }
        catch (Exception ex)
        {
            _main.Log($"Personen: {ex.Message}");
        }
        OnPropertyChanged(nameof(HasCompanions));
        OnPropertyChanged(nameof(HasTimeline));
    }

    private void UpdateBirthdayNote(DateOnly? birthday) =>
        BirthdayNote = birthday is { } b && PhotoIndex.AgeOn(b, DateTime.Today) is { } age ? $"heute {age} Jahre" : "";

    private async Task SaveBirthdayAsync()
    {
        if (Current is not { IsPerson: true } entry) return;
        DateOnly? birthday = null;
        var text = BirthdayText.Trim();
        if (text.Length > 0)
        {
            if (!DateOnly.TryParseExact(text, ["d.M.yyyy", "dd.MM.yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                BirthdayNote = "Bitte als TT.MM.JJJJ eingeben";
                return;
            }
            birthday = d;
        }
        var db = DatabasePath;
        await Task.Run(() => new PhotoIndex(db).SetBirthday(entry.Id, birthday));
        _main.Log($"Personen: Geburtstag von {entry.Name} {(birthday is { } x ? $"auf {x:dd.MM.yyyy} gesetzt" : "entfernt")}.");
        await LoadProfileAsync();
    }
}

/// <summary>Personen: the name filter above the person list.</summary>
public sealed partial class PeopleViewModel
{
    private string _personFilter = "";
    /// <summary>Only people whose name contains this (case and accents ignored) are listed.</summary>
    public string PersonFilter
    {
        get => _personFilter;
        set
        {
            if (!Set(ref _personFilter, value ?? "")) return;
            ApplyPersonFilter();
        }
    }

    public bool HasPersonFilter => PersonFilter.Trim().Length > 0;
    public bool HasNoPersonFilter => !HasPersonFilter;

    private string _personFilterNote = "";
    public string PersonFilterNote { get => _personFilterNote; private set => Set(ref _personFilterNote, value); }

    private ICommand? _selectFirstPersonCommand;
    public ICommand SelectFirstPersonCommand => _selectFirstPersonCommand ??= new RelayCommand(() =>
    {
        var first = System.Windows.Data.CollectionViewSource.GetDefaultView(Persons).Cast<PeopleEntry>().FirstOrDefault();
        if (first != null) SelectedPerson = first;
    });

    private ICommand? _clearPersonFilterCommand;
    public ICommand ClearPersonFilterCommand => _clearPersonFilterCommand ??= new RelayCommand(() => PersonFilter = "");

    private static string Fold(string text)
    {
        var d = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    /// <summary>Also called after the list is filled again.</summary>
    internal void ApplyPersonFilter()
    {
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(Persons);
        var needle = Fold(PersonFilter.Trim());
        view.Filter = needle.Length == 0 ? null : o => o is PeopleEntry p && Fold(p.Name).Contains(needle);
        int shown = view.Cast<object>().Count();
        PersonFilterNote = needle.Length == 0 ? "" : $"{shown:N0} von {Persons.Count:N0} Personen";
        OnPropertyChanged(nameof(HasPersonFilter));
        OnPropertyChanged(nameof(HasNoPersonFilter));
    }
}
