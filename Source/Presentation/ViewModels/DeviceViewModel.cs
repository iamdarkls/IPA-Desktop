using System;

namespace IpaDesktop;

public enum PhoneStatus { Disconnected, Detected, Checking, WaitingForTrust, Ready, Lost }

public sealed class DeviceViewModel : ObservableObject
{
    PhoneStatus status;
    string selectedKey, detail = "Подключите и разблокируйте iPhone — он появится автоматически.";
    bool busy;
    DeviceSnapshot snapshot;
    internal string Ios => status == PhoneStatus.Ready ? snapshot?.Ios : null;
    public string Summary => snapshot?.Summary ?? "";
    public string ServiceDetail => snapshot?.InstallationService ?? "";
    public bool HasSummary => snapshot != null;
    public bool ShowDetail => snapshot == null;
    public string SummaryTip => detail + Environment.NewLine + (snapshot?.InstallationService ?? "");
    public void ShowSnapshot(string key, DeviceSnapshot value)
    {
        if (key != selectedKey) return;
        snapshot = value; Changed(nameof(Summary)); Changed(nameof(ServiceDetail)); Changed(nameof(HasSummary)); Changed(nameof(ShowDetail)); Changed(nameof(SummaryTip));
    }
    string supportMessage = "Компоненты Apple: проверка при запуске", supportDetails;
    public string SupportMessage => supportMessage;
    public string SupportDetails => supportDetails;
    public void SetSupportReport(string message, string details)
    {
        supportMessage = message; supportDetails = details;
        Changed(nameof(SupportMessage)); Changed(nameof(SupportDetails));
    }
    public PhoneStatus Status => status;
    public string SelectedKey => selectedKey;
    public string Title => status switch
    {
        PhoneStatus.Ready => "Готов к установке",
        PhoneStatus.WaitingForTrust => "Ожидает доверия",
        PhoneStatus.Checking => "Проверка связи",
        PhoneStatus.Lost => "Связь потеряна",
        PhoneStatus.Detected => "iPhone подключён",
        _ => "Не подключён"
    };
    public string Detail => detail;
    public string ActionText => status == PhoneStatus.Lost ? "Восстановить связь" : "Проверить связь";
    public DelegateCommand CheckCommand { get; }
    public Action CheckRequested { get; set; }
    public DeviceViewModel() => CheckCommand = new(() => CheckRequested?.Invoke(), () => !busy && selectedKey != null);
    public void Select(string key, bool lost, bool ready)
    {
        if (selectedKey == key) return;
        selectedKey = key;
        ShowSnapshot(key, null);
        SetState(key == null ? (lost ? PhoneStatus.Lost : PhoneStatus.Disconnected) : ready ? PhoneStatus.Ready : lost ? PhoneStatus.Lost : PhoneStatus.Detected,
            key == null ? "Подключите и разблокируйте iPhone. Очередь автоматически не запускается." :
            ready ? "Доверие и связь с выбранным iPhone проверены." : "Перед установкой проверим доверие. Можно проверить связь сейчас.");
        Changed(nameof(SelectedKey)); CheckCommand.Refresh();
    }
    public void SetState(PhoneStatus value, string message)
    {
        if (value is PhoneStatus.Disconnected or PhoneStatus.Lost or PhoneStatus.WaitingForTrust) ShowSnapshot(selectedKey, null);
        status = value; detail = message;
        Changed(nameof(SummaryTip));
        Changed(nameof(Status)); Changed(nameof(Title)); Changed(nameof(Detail)); Changed(nameof(ActionText)); CheckCommand.Refresh();
    }
    public void SetBusy(bool value) { busy = value; CheckCommand.Refresh(); }
}
