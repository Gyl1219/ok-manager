using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;
using ScriptManager.Core.Services.Notifications;

namespace ScriptManager.App.ViewModels;

public sealed record ChannelTypeOption(NotificationChannelType Type, string Label)
{
    public override string ToString() => Label;
}

public sealed record TriggerOption(NotificationTrigger Trigger, string Label)
{
    public override string ToString() => Label;
}

public sealed record SmtpPresetOption(string Key, string Label, string Host, int Port)
{
    public override string ToString() => Label;
}

/// <summary>Notifications page: when to push finished runs, and the channels to push them to.</summary>
public partial class NotificationsViewModel : ViewModelBase
{
    private readonly StateStoreService _stateStore;
    private readonly AppState _appState;
    private readonly NotificationService _service;
    private readonly DispatcherTimer _saveTimer;
    private bool _isLoading;

    public NotificationsViewModel(StateStoreService stateStore, AppState appState, NotificationService service)
    {
        _stateStore = stateStore;
        _appState = appState;
        _service = service;
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += async (_, _) =>
        {
            _saveTimer.Stop();
            await SaveNowAsync();
        };

        _channelTypes = BuildChannelTypes();
        _selectedNewType = _channelTypes[0];
        _triggers = BuildTriggers();
        _selectedTrigger = _triggers[0];
        ApplyLoadedState();
    }

    public ObservableCollection<NotificationChannelItemViewModel> Channels { get; } = new();

    [ObservableProperty]
    private IReadOnlyList<ChannelTypeOption> _channelTypes;

    [ObservableProperty]
    private ChannelTypeOption _selectedNewType;

    [ObservableProperty]
    private IReadOnlyList<TriggerOption> _triggers;

    [ObservableProperty]
    private TriggerOption _selectedTrigger;

    [ObservableProperty]
    private bool _notifyQueueRuns;

    [ObservableProperty]
    private bool _notifySingleRuns;

    [ObservableProperty]
    private bool _sendDetailedReport;

    public bool HasNoChannels => Channels.Count == 0;

    private static IReadOnlyList<ChannelTypeOption> BuildChannelTypes() =>
        Enum.GetValues<NotificationChannelType>()
            .Select(t => new ChannelTypeOption(t, NotificationService.TypeName(t)))
            .ToArray();

    private static IReadOnlyList<TriggerOption> BuildTriggers() => new[]
    {
        new TriggerOption(NotificationTrigger.Always, Loc.Get("Notify_TriggerAlways")),
        new TriggerOption(NotificationTrigger.ProblemsOnly, Loc.Get("Notify_TriggerProblems")),
        new TriggerOption(NotificationTrigger.FailuresOnly, Loc.Get("Notify_TriggerFailures"))
    };

    /// <summary>Rebuilds the page from <see cref="AppState.Notification"/> (after the async startup load).</summary>
    public void ApplyLoadedState()
    {
        _isLoading = true;
        try
        {
            var s = _appState.Notification;
            NotifyQueueRuns = s.NotifyQueueRuns;
            NotifySingleRuns = s.NotifySingleRuns;
            SendDetailedReport = s.SendDetailedReport;
            SelectedTrigger = Triggers.FirstOrDefault(t => t.Trigger == s.Trigger) ?? Triggers[0];
            Channels.Clear();
            foreach (var c in s.Channels)
                Channels.Add(CreateItem(c.Clone()));
            OnPropertyChanged(nameof(HasNoChannels));
        }
        finally
        {
            _isLoading = false;
        }
    }

    public void RefreshLocalization()
    {
        _isLoading = true;
        try
        {
            var type = SelectedNewType.Type;
            var trigger = SelectedTrigger.Trigger;
            ChannelTypes = BuildChannelTypes();
            SelectedNewType = ChannelTypes.First(t => t.Type == type);
            Triggers = BuildTriggers();
            SelectedTrigger = Triggers.First(t => t.Trigger == trigger);
            foreach (var c in Channels) c.RefreshLocalization();
        }
        finally
        {
            _isLoading = false;
        }
    }

    partial void OnNotifyQueueRunsChanged(bool value) => ScheduleSave();
    partial void OnNotifySingleRunsChanged(bool value) => ScheduleSave();
    partial void OnSendDetailedReportChanged(bool value) => ScheduleSave();
    partial void OnSelectedTriggerChanged(TriggerOption value) => ScheduleSave();

    [RelayCommand]
    private void AddChannel()
    {
        var type = SelectedNewType.Type;
        var config = new NotificationChannelConfig { Type = type };
        if (type == NotificationChannelType.Smtp)
        {
            config.SmtpHost = "smtp.qq.com";
            config.SmtpPort = 465;
        }
        else if (type == NotificationChannelType.CustomWebhook)
        {
            config.Template = NotificationSender.DefaultWebhookTemplate;
            config.Headers = "{}";
        }
        Channels.Add(CreateItem(config));
        OnPropertyChanged(nameof(HasNoChannels));
        ScheduleSave();
    }

    private NotificationChannelItemViewModel CreateItem(NotificationChannelConfig config) =>
        new(config, ScheduleSave, RemoveChannel, TestChannelAsync);

    private void RemoveChannel(NotificationChannelItemViewModel item)
    {
        Channels.Remove(item);
        OnPropertyChanged(nameof(HasNoChannels));
        ScheduleSave();
    }

    private async Task<string?> TestChannelAsync(NotificationChannelConfig config)
    {
        await SaveNowAsync();
        return await Task.Run(() => _service.SendTestAsync(config.Clone()));
    }

    private void ScheduleSave()
    {
        if (_isLoading) return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>Writes pending edits now (also called when leaving the page or closing).</summary>
    public async Task SaveNowAsync()
    {
        _saveTimer.Stop();
        _appState.Notification = new NotificationSettings
        {
            Trigger = SelectedTrigger.Trigger,
            NotifyQueueRuns = NotifyQueueRuns,
            NotifySingleRuns = NotifySingleRuns,
            SendDetailedReport = SendDetailedReport,
            Channels = Channels.Select(c => c.Config.Clone()).ToList()
        };
        await _stateStore.SaveAsync(_appState);
    }
}

/// <summary>One channel card on the Notifications page.</summary>
public partial class NotificationChannelItemViewModel : ObservableObject
{
    private readonly Action _changed;
    private readonly Action<NotificationChannelItemViewModel> _remove;
    private readonly Func<NotificationChannelConfig, Task<string?>> _test;

    public NotificationChannelItemViewModel(
        NotificationChannelConfig config,
        Action changed,
        Action<NotificationChannelItemViewModel> remove,
        Func<NotificationChannelConfig, Task<string?>> test)
    {
        Config = config;
        _changed = changed;
        _remove = remove;
        _test = test;
        _smtpPresets = BuildSmtpPresets();
        _selectedSmtpPreset = MatchPreset(config.SmtpHost);
    }

    public NotificationChannelConfig Config { get; }
    public NotificationChannelType Type => Config.Type;

    public string TypeName => NotificationService.TypeName(Type);
    public string Hint => Loc.Get("Notify_Hint_" + Type);

    public bool IsSmtp => Type == NotificationChannelType.Smtp;
    public bool IsCustomWebhook => Type == NotificationChannelType.CustomWebhook;
    public bool IsBark => Type == NotificationChannelType.Bark;
    public bool IsPushPlus => Type == NotificationChannelType.PushPlus;

    /// <summary>Channels configured by a webhook URL.</summary>
    public bool ShowUrl => Type is NotificationChannelType.WeCom or NotificationChannelType.DingTalk
        or NotificationChannelType.Feishu or NotificationChannelType.Discord or NotificationChannelType.CustomWebhook;

    public bool ShowToken => Type is NotificationChannelType.ServerChan or NotificationChannelType.PushPlus or NotificationChannelType.Bark;
    public bool ShowSecret => Type is NotificationChannelType.DingTalk or NotificationChannelType.Feishu;
    public bool HasSecretFields => ShowToken || ShowSecret || IsSmtp;
    public bool HasFields => Type != NotificationChannelType.System;
    public bool ShowFooter => HasSecretFields || !string.IsNullOrEmpty(TestStatus);

    public string TokenLabel => Type switch
    {
        NotificationChannelType.ServerChan => Loc.Get("Notify_FieldSendKey"),
        NotificationChannelType.Bark => Loc.Get("Notify_FieldDeviceKey"),
        _ => Loc.Get("Notify_FieldToken")
    };

    public string UrlPlaceholder => Type switch
    {
        NotificationChannelType.WeCom => "https://qyapi.weixin.qq.com/cgi-bin/webhook/send?key=…",
        NotificationChannelType.DingTalk => "https://oapi.dingtalk.com/robot/send?access_token=…",
        NotificationChannelType.Feishu => "https://open.feishu.cn/open-apis/bot/v2/hook/…",
        NotificationChannelType.Discord => "https://discord.com/api/webhooks/…",
        _ => "https://"
    };

    public IReadOnlyList<string> Methods { get; } = new[] { "POST", "GET" };

    private bool _suppressPresetApply;

    [ObservableProperty]
    private IReadOnlyList<SmtpPresetOption> _smtpPresets;

    [ObservableProperty]
    private SmtpPresetOption _selectedSmtpPreset;

    partial void OnSelectedSmtpPresetChanged(SmtpPresetOption value)
    {
        if (value is null || _suppressPresetApply || value.Key == "custom") return;
        SmtpHost = value.Host;
        SmtpPort = value.Port;
    }

    private static IReadOnlyList<SmtpPresetOption> BuildSmtpPresets() => new[]
    {
        new SmtpPresetOption("qq", Loc.Get("Notify_SmtpPresetQQ"), "smtp.qq.com", 465),
        new SmtpPresetOption("163", Loc.Get("Notify_SmtpPreset163"), "smtp.163.com", 465),
        new SmtpPresetOption("custom", Loc.Get("Notify_SmtpPresetCustom"), string.Empty, 465)
    };

    private SmtpPresetOption MatchPreset(string host) =>
        SmtpPresets.FirstOrDefault(p => p.Key != "custom" && string.Equals(p.Host, host?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? SmtpPresets[^1];

    public void RefreshLocalization()
    {
        var key = SelectedSmtpPreset.Key;
        SmtpPresets = BuildSmtpPresets();
        _suppressPresetApply = true;
        SelectedSmtpPreset = SmtpPresets.First(p => p.Key == key);
        _suppressPresetApply = false;
        OnPropertyChanged(nameof(TypeName));
        OnPropertyChanged(nameof(Hint));
        OnPropertyChanged(nameof(TokenLabel));
    }

    private void Set<T>(T current, T value, Action<T> apply, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        apply(value);
        OnPropertyChanged(name);
        _changed();
    }

    public bool Enabled { get => Config.Enabled; set => Set(Config.Enabled, value, v => Config.Enabled = v); }
    public string Name { get => Config.Name; set => Set(Config.Name, value ?? string.Empty, v => Config.Name = v); }
    public string Url { get => Config.Url; set => Set(Config.Url, value ?? string.Empty, v => Config.Url = v); }
    public string Token { get => Config.Token; set => Set(Config.Token, value ?? string.Empty, v => Config.Token = v); }
    public string Secret { get => Config.Secret; set => Set(Config.Secret, value ?? string.Empty, v => Config.Secret = v); }
    public string Topic { get => Config.Topic; set => Set(Config.Topic, value ?? string.Empty, v => Config.Topic = v); }

    public string SmtpHost
    {
        get => Config.SmtpHost;
        set
        {
            Set(Config.SmtpHost, value ?? string.Empty, v => Config.SmtpHost = v);
            var match = MatchPreset(Config.SmtpHost);
            if (match.Key != SelectedSmtpPreset.Key && !(match.Key == "custom" && SelectedSmtpPreset.Key == "custom"))
            {
                _suppressPresetApply = true;
                SelectedSmtpPreset = match;
                _suppressPresetApply = false;
            }
        }
    }

    public decimal? SmtpPort
    {
        get => Config.SmtpPort;
        set => Set(Config.SmtpPort, (int)Math.Clamp(value ?? 465, 1, 65535), v => Config.SmtpPort = v);
    }

    public string SmtpUser { get => Config.SmtpUser; set => Set(Config.SmtpUser, value ?? string.Empty, v => Config.SmtpUser = v); }
    public string SmtpPassword { get => Config.SmtpPassword; set => Set(Config.SmtpPassword, value ?? string.Empty, v => Config.SmtpPassword = v); }
    public string SmtpTo { get => Config.SmtpTo; set => Set(Config.SmtpTo, value ?? string.Empty, v => Config.SmtpTo = v); }
    public string Method { get => Config.Method; set => Set(Config.Method, value ?? "POST", v => Config.Method = v); }
    public string Headers { get => Config.Headers; set => Set(Config.Headers, value ?? string.Empty, v => Config.Headers = v); }
    public string Template { get => Config.Template; set => Set(Config.Template, value ?? string.Empty, v => Config.Template = v); }

    [ObservableProperty]
    private bool _showSecrets;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCommand))]
    private bool _isTesting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFooter))]
    private string _testStatus = string.Empty;

    [ObservableProperty]
    private bool _testFailed;

    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestAsync()
    {
        IsTesting = true;
        TestFailed = false;
        TestStatus = Loc.Get("Notify_Testing");
        try
        {
            var error = await _test(Config);
            TestFailed = error is not null;
            TestStatus = error is null ? Loc.Get("Notify_TestOk") : Loc.Format("Notify_TestFailed", error);
        }
        finally
        {
            IsTesting = false;
        }
    }

    private bool CanTest() => !IsTesting;

    [RelayCommand]
    private void Remove() => _remove(this);
}
