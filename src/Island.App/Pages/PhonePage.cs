using System.Windows;
using System.Windows.Controls;
using Island.App.Controls;
using Island.App.Host;
using Island.App.Overlay;
using Island.Platform.Phone;

namespace Island.App.Pages;

/// <summary>
/// Телефон через KDE Connect: найти его звонком, отправить буфер обмена или файл. Файл можно
/// просто бросить на остров, пока открыта эта страница. Уведомления с телефона KDE Connect
/// показывает как уведомления Windows — в остров они попадают сами.
/// </summary>
internal sealed class PhonePage : PageBase
{
    private readonly StackPanel _body = new();
    private IReadOnlyList<PhoneDevice> _devices = [];
    private PhoneDevice? _device;

    public PhonePage(PanelView panel) : base(panel, "phone", 250)
    {
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Root.Children.Add(Header("Телефон", Ui.IconButton(Icons.Refresh, () => _ = ReloadAsync(rescan: true), "Найти телефоны заново", 30, 13)).At(0, 0));
        Root.Children.Add(_body.At(1, 0));
    }

    protected override void Shown() => _ = ReloadAsync(rescan: false);

    public override bool AcceptDrop(IDataObject data)
    {
        if (_device is null || data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
            return false;

        _ = SendFilesAsync(_device, files);
        return true;
    }

    private async Task ReloadAsync(bool rescan)
    {
        if (rescan)
            KdeConnect.Rescan();

        _body.Children.Clear();
        if (!KdeConnect.IsInstalled)
        {
            _body.Children.Add(Ui.Wrapped("Остров связывается с телефоном через бесплатную программу KDE Connect. Установите её на компьютер и на Android, сопрягите устройства — и здесь появятся звонок на телефон, отправка буфера и файлов.", 13, Ui.Muted).Margin(2, 4, 40, 12));
            var install = Ui.ChipButton(Icons.Download, "Скачать KDE Connect", () => IslandActions.OpenExternal("https://kdeconnect.kde.org/download.html"));
            install.Tag = "on";
            install.HorizontalAlignment = HorizontalAlignment.Left;
            _body.Children.Add(install);
            return;
        }

        _body.Children.Add(Ui.Label("Ищу телефоны…", 13, Ui.Faint).Margin(2, 4, 0, 0));
        _devices = await KdeConnect.DevicesAsync();
        _device = _devices.FirstOrDefault(device => device.Id == _device?.Id) ?? _devices.FirstOrDefault();
        Render();
    }

    private void Render()
    {
        _body.Children.Clear();
        if (_devices.Count == 0)
        {
            _body.Children.Add(Ui.Wrapped("Сопряжённых телефонов в сети нет. Откройте KDE Connect на телефоне и на компьютере — оба должны быть в одной сети Wi-Fi.", 13, Ui.Muted).Margin(2, 4, 40, 0));
            return;
        }

        var chips = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        foreach (var device in _devices)
        {
            var chip = Ui.ChipButton(Icons.Phone, device.Name, () =>
            {
                _device = device;
                Render();
            });
            chip.Tag = device.Id == _device?.Id ? "on" : null;
            chip.Margin = new Thickness(0, 0, 6, 6);
            chips.Children.Add(chip);
        }

        _body.Children.Add(chips);

        var actions = new WrapPanel();
        actions.Children.Add(ActionButton(Icons.Bell, "Найти телефон", "Телефон зазвонит", device => KdeConnect.RingAsync(device.Id), "Телефон звонит"));
        actions.Children.Add(ActionButton(Icons.Clipboard, "Отправить буфер", "Буфер обмена компьютера окажется в буфере телефона", device => KdeConnect.SendClipboardAsync(device.Id), "Буфер отправлен"));
        actions.Children.Add(ActionButton(Icons.Document, "Отправить файл…", "Выбрать файл для отправки", PickAndSendAsync, null));
        _body.Children.Add(actions);
        _body.Children.Add(Ui.Wrapped("Файл можно бросить прямо на остров — он уйдёт на выбранный телефон. Уведомления с телефона появляются в острове сами.", 12, Ui.Faint).Margin(2, 12, 40, 0));
    }

    private Button ActionButton(string glyph, string title, string tip, Func<PhoneDevice, Task<bool>> run, string? done)
    {
        var button = Ui.ChipButton(glyph, title, () => { }, tip);
        button.Padding = new Thickness(13, 9, 14, 9);
        button.Margin = new Thickness(0, 0, 8, 8);
        button.Click += async (_, _) =>
        {
            if (_device is not { } device)
                return;

            var ok = await run(device);
            if (!ok)
                Services.Notify("Телефон не ответил", Icons.Warning, "warn");
            else if (done is not null)
                Services.Notify(done, Icons.Phone);
        };
        return button;
    }

    private async Task<bool> PickAndSendAsync(PhoneDevice device)
    {
        string[] files;
        using (Panel.Window.HoldOpen("phone-file"))
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Файл для телефона", Multiselect = true };
            if (dialog.ShowDialog() != true)
                return true;
            files = dialog.FileNames;
        }

        await SendFilesAsync(device, files);
        return true;
    }

    private async Task SendFilesAsync(PhoneDevice device, string[] files)
    {
        var sent = 0;
        foreach (var file in files)
        {
            if (await KdeConnect.SendFileAsync(device.Id, file))
                sent++;
        }

        Services.Notify(sent == files.Length
            ? new ToastInfo(sent == 1 ? "Файл отправлен на телефон" : $"Отправлено файлов: {sent}", Icons.Phone)
            : new ToastInfo("Часть файлов не отправилась — телефон не ответил", Icons.Warning, "warn", 3.5));
    }
}
