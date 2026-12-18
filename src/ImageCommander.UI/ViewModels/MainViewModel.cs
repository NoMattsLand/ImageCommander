using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using ImageCommander.Logic.Devices;
using ImageCommander.Logic.Duplicates;
using ImageCommander.Logic.Import;
using ImageCommander.Logic.Infrastructure;
using Microsoft.Win32;

namespace ImageCommander.UI.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly AppSettings _settings;
    private readonly DeviceMonitor _monitor = new();
    private readonly PhoneImporter _importer = new();

    public ObservableCollection<PhoneViewModel> Phones { get; } = new();
    public ObservableCollection<string> LogLines { get; } = new();
    public DuplicatesViewModel Duplicates { get; }
    public AlignmentViewModel Alignment { get; }
    public RecognitionViewModel Recognition { get; }
    public PeopleViewModel People { get; }
    public SettingsViewModel Settings { get; }
    public FolderImportViewModel FolderImport { get; }
    public SimilarViewModel Similar { get; }
    public ContentService Content { get; }
    public EventsViewModel Events { get; }
    public MapViewModel Map { get; }

    /// <summary>The Personen tab asks to show the Bilder ansehen tab (with a person filter set).</summary>
    public event Action? RecognitionRequested;

    public void ShowRecognition() => RecognitionRequested?.Invoke();

    public ICommand BrowseCommand { get; }
    public ICommand OpenDestinationCommand { get; }
    public ICommand OpenLogFolderCommand { get; }

    public MainViewModel(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _settings = SettingsStore.Load();
        Content = new ContentService(this);

        foreach (var known in _settings.Phones)
        {
            var vm = new PhoneViewModel(this, known.Key, known.Name, known.Model) { IsKnown = true };
            vm.LastImport = FormatLastImport(known.LastImport);
            vm.SetStatus(StatusKind.Idle, "Not connected");
            Phones.Add(vm);
        }

        Duplicates = new DuplicatesViewModel(this, dispatcher);
        Alignment = new AlignmentViewModel(this, dispatcher);
        Recognition = new RecognitionViewModel(this, dispatcher);
        People = new PeopleViewModel(this, dispatcher);
        Settings = new SettingsViewModel(this);
        FolderImport = new FolderImportViewModel(this, dispatcher);
        Similar = new SimilarViewModel(this, dispatcher);
        Events = new EventsViewModel(this, dispatcher);
        Map = new MapViewModel(this);
        BrowseCommand = new RelayCommand(Browse);
        OpenDestinationCommand = new RelayCommand(() => OpenFolder(DestinationRoot));
        OpenLogFolderCommand = new RelayCommand(() => OpenFolder(AppPaths.DataDirectory));

        _monitor.PhoneArrived += p => _dispatcher.BeginInvoke(() => OnPhoneArrived(p));
        _monitor.PhoneRemoved += p => _dispatcher.BeginInvoke(() => OnPhoneRemoved(p));
        _monitor.Log += m => Log(m);
    }

    public void Start()
    {
        Log("Waiting for phones. Connect a phone by USB and choose \"File transfer\" on it.");
        _monitor.Start();
        LoadArchiveViews();
    }

    private void LoadArchiveViews()
    {
        _ = Duplicates.LoadAsync();
        _ = Recognition.LoadAsync();
        _ = People.LoadAsync();
        _ = Settings.RefreshAsync();
        Similar.Reset();
        Events.Reset();
        Map.Reset();
    }

    /// <summary>A person was hidden or shown again in the settings: every tab drops or brings back their pictures.</summary>
    internal async Task HiddenPersonsChangedAsync()
    {
        await Task.WhenAll(Recognition.LoadAsync(), People.RefreshAsync(), Alignment.UpdateHiddenAsync());
        Similar.Reset(); // its groups may show pictures of the person
    }

    /// <summary>Windows reported a device change; check right away instead of waiting for the next poll.</summary>
    public void DevicesChanged() => _monitor.PollNow();

    // ---- settings -------------------------------------------------------------------------

    public string DestinationRoot
    {
        get => _settings.DestinationRoot;
        set
        {
            if (_settings.DestinationRoot == value) return;
            _settings.DestinationRoot = value;
            OnPropertyChanged();
            SaveSettings();
            Alignment.Reset();
            LoadArchiveViews();
        }
    }

    public bool AutoImport
    {
        get => _settings.AutoImport;
        set { _settings.AutoImport = value; OnPropertyChanged(); SaveSettings(); }
    }

    public bool IncludeVideos
    {
        get => _settings.IncludeVideos;
        set { _settings.IncludeVideos = value; OnPropertyChanged(); SaveSettings(); }
    }

    public bool IncludeWhatsAppSent
    {
        get => _settings.IncludeWhatsAppSent;
        set { _settings.IncludeWhatsAppSent = value; OnPropertyChanged(); SaveSettings(); }
    }

    public bool HasNoPhones => Phones.Count == 0;

    /// <summary>Saved view options of "Bilder ansehen"; changes are saved with <see cref="SaveSettings"/>.</summary>
    internal ViewerSettings Viewer => _settings.Viewer ??= new ViewerSettings();

    /// <summary>Album folders are updated as soon as an album changes.</summary>
    internal bool AlbumsAutoSync
    {
        get => _settings.AlbumsAutoSync;
        set { _settings.AlbumsAutoSync = value; SaveSettings(); }
    }

    internal void SaveSettings()
    {
        foreach (var vm in Phones.Where(p => p.IsKnown))
        {
            var entry = _settings.Phones.FirstOrDefault(k => k.Key == vm.Key);
            if (entry == null) _settings.Phones.Add(entry = new KnownPhone { Key = vm.Key });
            entry.Name = vm.Name;
            entry.Model = vm.Model;
        }
        _settings.Phones.RemoveAll(k => !Phones.Any(p => p.IsKnown && p.Key == k.Key));
        try { SettingsStore.Save(_settings); }
        catch (Exception ex) { Log($"Could not save settings: {ex.Message}"); }
    }

    private void Browse()
    {
        var dialog = new OpenFolderDialog { Title = "Zielordner (Archiv mit den Jahresordnern)", InitialDirectory = Directory.Exists(DestinationRoot) ? DestinationRoot : null };
        if (dialog.ShowDialog() == true) DestinationRoot = dialog.FolderName;
    }

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { Log($"Cannot open {path}: {ex.Message}"); }
    }

    // ---- phones ---------------------------------------------------------------------------

    private void OnPhoneArrived(PhoneInfo info)
    {
        var vm = Phones.FirstOrDefault(p => p.Key == info.Key);
        if (vm == null)
        {
            vm = new PhoneViewModel(this, info.Key, info.Name, info.Model);
            vm.SetStatus(StatusKind.Warning, "New phone. Click \"Add phone\" to import its pictures automatically.");
            Phones.Add(vm);
            OnPropertyChanged(nameof(HasNoPhones));
        }
        else if (string.IsNullOrEmpty(vm.Model))
        {
            vm.Model = info.Model;
        }

        vm.DeviceId = info.DeviceId;
        Log($"{vm.Name} connected.");

        if (vm.IsKnown)
        {
            if (AutoImport) StartImport(vm, manual: false);
            else vm.SetStatus(StatusKind.Idle, "Connected. Click \"Import now\" to copy new pictures.");
        }
    }

    private void OnPhoneRemoved(PhoneInfo info)
    {
        var vm = Phones.FirstOrDefault(p => p.Key == info.Key);
        if (vm == null) return;

        vm.DeviceId = null;
        Log($"{vm.Name} disconnected.");
        if (vm.IsBusy)
        {
            vm.Cts?.Cancel(); // the import notices too, this just makes it stop faster
        }
        else if (!vm.IsKnown)
        {
            Phones.Remove(vm);
            OnPropertyChanged(nameof(HasNoPhones));
        }
        else if (vm.StatusKind is StatusKind.Idle or StatusKind.Working)
        {
            vm.SetStatus(StatusKind.Idle, "Not connected");
        }
    }

    internal void AddPhone(PhoneViewModel vm)
    {
        vm.IsKnown = true;
        SaveSettings();
        Log($"{vm.Name} added. New pictures are imported whenever it is connected.");
        if (vm.IsConnected) StartImport(vm, manual: true);
    }

    internal void ForgetPhone(PhoneViewModel vm)
    {
        vm.IsKnown = false;
        SaveSettings();
        if (vm.IsConnected) vm.SetStatus(StatusKind.Warning, "Not imported from. Click \"Add phone\" to import its pictures.");
        else Phones.Remove(vm);
        OnPropertyChanged(nameof(HasNoPhones));
        Log($"{vm.Name} removed from the list. (Its import history is kept, so re-adding it will not copy everything again.)");
    }

    // ---- import ---------------------------------------------------------------------------

    internal void StartImport(PhoneViewModel vm, bool manual)
    {
        if (vm.IsBusy || !vm.IsConnected || !vm.IsKnown) return;
        vm.RunningImport = ImportAsync(vm, manual);
    }

    private async Task ImportAsync(PhoneViewModel vm, bool manual)
    {

        using var cts = new CancellationTokenSource();
        vm.Cts = cts;
        vm.UserCancelled = false;
        vm.IsBusy = true;
        vm.ClearProgress();
        vm.SetStatus(StatusKind.Working, "Connecting…");

        var options = new ImportOptions
        {
            DestinationRoot = DestinationRoot,
            IncludeVideos = IncludeVideos,
            IncludeWhatsAppSent = IncludeWhatsAppSent,
        };
        Log($"{vm.Name}: import started{(manual ? "" : " automatically")} into {options.DestinationRoot}");

        try
        {
            while (true)
            {
                var deviceId = vm.DeviceId;
                var result = deviceId == null
                    ? new ImportResult(ImportOutcome.DeviceDisconnected, 0, 0, 0, 0, 0)
                    : await Task.Run(() => RunSession(vm, deviceId, options, cts.Token));

                // Locked phone or USB mode "Charging only": wait for the user to unlock it.
                if (result.Outcome == ImportOutcome.NoStorage && vm.IsConnected && !cts.IsCancellationRequested)
                {
                    vm.ClearProgress();
                    vm.SetStatus(StatusKind.Warning, "Phone is locked or not in \"File transfer\" mode. Unlock it and tap the USB notification → File transfer.");
                    try { await Task.Delay(TimeSpan.FromSeconds(4), cts.Token); }
                    catch (OperationCanceledException) { ShowResult(vm, result with { Outcome = ImportOutcome.Cancelled }); break; }
                    continue;
                }

                ShowResult(vm, result);
                break;
            }
        }
        finally
        {
            vm.IsBusy = false;
            vm.Cts = null;
        }
    }

    private ImportResult RunSession(PhoneViewModel vm, string deviceId, ImportOptions options, CancellationToken ct)
    {
        IPhoneConnection phone;
        try
        {
            phone = MtpPhoneConnection.Open(deviceId);
        }
        catch (Exception ex)
        {
            return new ImportResult(ImportOutcome.DeviceDisconnected, 0, 0, 0, 0, 0, $"Could not open the phone: {ex.Message}");
        }

        using (phone)
        {
            ImportLedger ledger;
            try { ledger = new ImportLedger(AppPaths.LedgerFile(vm.Key)); }
            catch (Exception ex) { return new ImportResult(ImportOutcome.DestinationError, 0, 0, 0, 0, 0, $"Could not open the import history: {ex.Message}"); }

            CrcIndex? index = null;
            try { index = CrcIndex.For(options.DestinationRoot); }
            catch (Exception ex) { Log($"{vm.Name}: CRC index not available, duplicates are not checked: {ex.Message}"); }
            var withIndex = new ImportOptions
            {
                DestinationRoot = options.DestinationRoot,
                IncludeVideos = options.IncludeVideos,
                IncludeWhatsAppSent = options.IncludeWhatsAppSent,
                CrcIndex = index,
            };

            using (ledger)
            {
                return _importer.Run(phone, withIndex, ledger,
                    progress: p => _dispatcher.BeginInvoke(() => vm.ApplyProgress(p)),
                    log: m => Log($"{vm.Name}: {m}"),
                    ct);
            }
        }
    }

    private void ShowResult(PhoneViewModel vm, ImportResult r)
    {
        vm.ClearProgress();
        var counts = r.FilesCopied > 0 || r.FilesAlreadyPresent > 0
            ? $"{r.FilesCopied} copied ({PhoneImporter.FormatBytes(r.BytesCopied)})" + (r.FilesAlreadyPresent > 0 ? $", {r.FilesAlreadyPresent} were already in the archive" : "")
            : null;

        var outcome = r.Outcome;
        if (outcome == ImportOutcome.Cancelled && !vm.UserCancelled && !vm.IsConnected)
            outcome = ImportOutcome.DeviceDisconnected;

        switch (outcome)
        {
            case ImportOutcome.Completed:
                vm.SetStatus(StatusKind.Success, r.FilesFound == 0 ? "Up to date. No new pictures." : Sentences("Done", counts));
                MarkImported(vm);
                break;
            case ImportOutcome.CompletedWithErrors:
                vm.SetStatus(StatusKind.Warning, Sentences("Finished with problems", counts, r.Error));
                MarkImported(vm);
                break;
            case ImportOutcome.Cancelled:
                vm.SetStatus(StatusKind.Warning, Sentences("Cancelled", counts, "The rest is copied next time"));
                break;
            case ImportOutcome.DeviceDisconnected:
                vm.SetStatus(StatusKind.Error, Sentences("Connection lost", counts, "Reconnect the phone to continue where it stopped"));
                break;
            case ImportOutcome.NoStorage:
                vm.SetStatus(StatusKind.Warning, "Phone is locked or not in \"File transfer\" mode.");
                break;
            case ImportOutcome.DestinationError:
                vm.SetStatus(StatusKind.Error, $"Cannot write to the archive: {r.Error}");
                break;
        }

        Log($"{vm.Name}: {Sentences(outcome.ToString(), counts, r.Error)}");
        _ = Duplicates.LoadAsync(); // sync may have recorded new duplicates
        if (r.FilesCopied > 0) _ = UpdateIndexAfterImportAsync();
    }

    /// <summary>New pictures (from a phone or a folder) become searchable by time and place, then by person
    /// (once faces were searched before).</summary>
    internal async Task UpdateIndexAfterImportAsync()
    {
        await Recognition.RunAfterImportAsync();
        await People.StartScan(automatic: true);
    }

    private static string Sentences(params string?[] parts) =>
        string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.TrimEnd('.') + "."));

    private void MarkImported(PhoneViewModel vm)
    {
        var entry = _settings.Phones.FirstOrDefault(k => k.Key == vm.Key);
        if (entry == null) return;
        entry.LastImport = DateTime.Now;
        vm.LastImport = FormatLastImport(entry.LastImport);
        SaveSettings();
    }

    private static string FormatLastImport(DateTime? time) =>
        time is { } t ? $"Last import {t:dd.MM.yyyy HH:mm}" : "Never imported";

    public bool IsImporting => Phones.Any(p => p.IsBusy) || FolderImport.IsBusy;

    /// <summary>Cancels running imports and waits for them to clean up their temporary files.</summary>
    public async Task StopAllAsync()
    {
        var running = Phones.Where(p => p.IsBusy).Select(p => { p.UserCancelled = true; p.Cts?.Cancel(); return p.RunningImport; })
            .OfType<Task>().ToList();
        await Task.WhenAll(
            Task.WhenAny(Task.WhenAll(running), Task.Delay(TimeSpan.FromSeconds(15))),
            FolderImport.StopAsync(),
            Duplicates.StopAsync(),
            Alignment.StopAsync(),
            Recognition.StopAsync(),
            People.StopAsync(),
            Similar.StopAsync());
    }

    // ---- log ------------------------------------------------------------------------------

    internal void Log(string message)
    {
        FileLog.Write(message);
        _dispatcher.BeginInvoke(() =>
        {
            LogLines.Add($"{DateTime.Now:HH:mm:ss}  {message}");
            while (LogLines.Count > 2000) LogLines.RemoveAt(0);
        });
    }

    public void Dispose() => _monitor.Dispose();
}
