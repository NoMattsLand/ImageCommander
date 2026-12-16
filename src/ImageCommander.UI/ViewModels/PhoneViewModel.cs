using System.Windows.Input;
using ImageCommander.Logic.Import;

namespace ImageCommander.UI.ViewModels;

public enum StatusKind { Idle, Working, Success, Warning, Error }

public sealed class PhoneViewModel : ObservableObject
{
    private readonly MainViewModel _owner;

    public PhoneViewModel(MainViewModel owner, string key, string name, string model)
    {
        _owner = owner;
        Key = key;
        _name = name;
        _model = model;
        AddCommand = new RelayCommand(() => _owner.AddPhone(this));
        ForgetCommand = new RelayCommand(() => _owner.ForgetPhone(this));
        ImportCommand = new RelayCommand(() => _owner.StartImport(this, manual: true), () => IsConnected && IsKnown && !IsBusy);
        CancelCommand = new RelayCommand(() => { UserCancelled = true; Cts?.Cancel(); }, () => IsBusy);
    }

    /// <summary>Serial number (stable across USB ports).</summary>
    public string Key { get; }

    private string _name;
    public string Name
    {
        get => _name;
        set { if (Set(ref _name, value) && IsKnown) _owner.SaveSettings(); }
    }

    private string _model;
    public string Model { get => _model; set => Set(ref _model, value); }

    public string Details => string.IsNullOrEmpty(Model) ? $"Serial {Key}" : $"{Model} · Serial {Key}";

    private string? _deviceId;
    /// <summary>Windows device id while attached, null otherwise.</summary>
    public string? DeviceId
    {
        get => _deviceId;
        set { if (Set(ref _deviceId, value)) { OnPropertyChanged(nameof(IsConnected)); OnButtonsChanged(); } }
    }

    public bool IsConnected => DeviceId != null;

    private bool _isKnown;
    public bool IsKnown { get => _isKnown; set { if (Set(ref _isKnown, value)) OnButtonsChanged(); } }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; set { if (Set(ref _isBusy, value)) OnButtonsChanged(); } }

    public bool ShowAdd => !IsKnown && IsConnected;
    public bool ShowImport => IsKnown && IsConnected && !IsBusy;
    public bool ShowCancel => IsBusy;
    public bool ShowForget => IsKnown && !IsBusy;

    private void OnButtonsChanged()
    {
        OnPropertyChanged(nameof(ShowAdd));
        OnPropertyChanged(nameof(ShowImport));
        OnPropertyChanged(nameof(ShowCancel));
        OnPropertyChanged(nameof(ShowForget));
        CommandManager.InvalidateRequerySuggested();
    }

    private string _status = "";
    public string Status { get => _status; private set => Set(ref _status, value); }

    private StatusKind _statusKind;
    public StatusKind StatusKind { get => _statusKind; private set => Set(ref _statusKind, value); }

    public void SetStatus(StatusKind kind, string text)
    {
        StatusKind = kind;
        Status = text;
    }

    private double _progress;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }

    private bool _isIndeterminate;
    public bool IsIndeterminate { get => _isIndeterminate; private set => Set(ref _isIndeterminate, value); }

    private string _progressText = "";
    public string ProgressText { get => _progressText; private set => Set(ref _progressText, value); }

    private string _lastImport = "";
    public string LastImport { get => _lastImport; set => Set(ref _lastImport, value); }

    internal CancellationTokenSource? Cts { get; set; }
    internal Task? RunningImport { get; set; }
    internal bool UserCancelled { get; set; }

    public ICommand AddCommand { get; }
    public ICommand ForgetCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand CancelCommand { get; }

    public void ApplyProgress(ImportProgress p)
    {
        switch (p.Phase)
        {
            case ImportPhase.Scanning:
                IsIndeterminate = true;
                ProgressText = "";
                SetStatus(StatusKind.Working, "Looking for new pictures…");
                break;
            case ImportPhase.Copying:
                IsIndeterminate = false;
                Progress = p.BytesTotal > 0 ? 100.0 * p.BytesCopied / p.BytesTotal : 100.0 * p.FilesProcessed / Math.Max(1, p.FilesTotal);
                ProgressText = $"{p.FilesProcessed} of {p.FilesTotal} files · {PhoneImporter.FormatBytes(p.BytesCopied)} of {PhoneImporter.FormatBytes(p.BytesTotal)}"
                    + (p.FilesFailed > 0 ? $" · {p.FilesFailed} failed" : "");
                SetStatus(StatusKind.Working, $"Copying {p.CurrentFile}");
                break;
            case ImportPhase.Finished:
                IsIndeterminate = false;
                break;
        }
    }

    public void ClearProgress()
    {
        IsIndeterminate = false;
        Progress = 0;
        ProgressText = "";
    }
}
