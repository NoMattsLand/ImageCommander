using System.Collections.ObjectModel;
using System.IO;
using ImageCommander.Logic.Recognition;

namespace ImageCommander.UI.ViewModels;

/// <summary>A named person in the settings; ticking it hides every picture showing them.</summary>
public sealed class HiddenPersonViewModel(SettingsViewModel owner, PersonInfo person) : ObservableObject
{
    public long Id { get; } = person.Id;
    public string Name { get; } = person.Name;
    public string Count { get; } = person.Photos == 1 ? "1 Bild" : $"{person.Photos:N0} Bilder";

    private bool _isHidden = person.Hidden;
    public bool IsHidden
    {
        get => _isHidden;
        set { if (Set(ref _isHidden, value)) _ = owner.SetHiddenAsync(this, value); }
    }
}

public sealed class SettingsViewModel(MainViewModel main) : ObservableObject
{
    public ObservableCollection<HiddenPersonViewModel> Persons { get; } = new();

    private string _hiddenText = "";
    public string HiddenText { get => _hiddenText; private set => Set(ref _hiddenText, value); }

    public bool HasNoPersons => Persons.Count == 0;

    private string DatabasePath => Path.Combine(main.DestinationRoot, PhotoIndex.FileName);

    /// <summary>Reloads the names (after naming, renaming or a new archive folder).</summary>
    public async Task RefreshAsync()
    {
        var db = DatabasePath;
        try
        {
            List<PersonInfo> persons = [];
            int hidden = 0;
            if (File.Exists(db))
            {
                (persons, hidden) = await Task.Run(() =>
                {
                    var index = new PhotoIndex(db);
                    return (index.Persons(includeHidden: true), index.HiddenPaths().Count);
                });
            }
            Persons.Clear();
            foreach (var p in persons) Persons.Add(new HiddenPersonViewModel(this, p));
            ShowCount(hidden);
        }
        catch (Exception ex)
        {
            HiddenText = $"Index kann nicht gelesen werden: {ex.Message}";
        }
        OnPropertyChanged(nameof(HasNoPersons));
    }

    private void ShowCount(int hidden) =>
        HiddenText = hidden == 0 ? "Zurzeit ist kein Bild ausgeblendet."
            : hidden == 1 ? "1 Bild ist ausgeblendet." : $"{hidden:N0} Bilder sind ausgeblendet.";

    internal async Task SetHiddenAsync(HiddenPersonViewModel person, bool hidden)
    {
        var db = DatabasePath;
        if (!File.Exists(db)) return;
        try
        {
            var count = await Task.Run(() =>
            {
                var index = new PhotoIndex(db);
                index.SetPersonHidden(person.Id, hidden);
                return index.HiddenPaths().Count;
            });
            ShowCount(count);
            main.Log($"Einstellungen: Bilder mit {person.Name} werden {(hidden ? "ausgeblendet" : "wieder gezeigt")}.");
        }
        catch (Exception ex)
        {
            HiddenText = $"Änderung fehlgeschlagen: {ex.Message}";
            return;
        }
        await main.HiddenPersonsChangedAsync();
    }
}
