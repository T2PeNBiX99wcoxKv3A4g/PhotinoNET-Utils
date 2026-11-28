using Photino.NET;

namespace PhotinoNetUtils.Interop;

/// <summary>
///     The tray icon, shown by the native layer. This class only turns the library's menu into the
///     ids and callbacks the native side reports, and keeps a failing action from escaping into the
///     message loop.
/// </summary>
internal sealed class PhotinoTrayIcon(
    string tooltip,
    string? iconPath,
    Action onOpen,
    IReadOnlyList<TrayMenuItem> menu) : ITrayIcon
{
    private bool _started;

    public bool Start()
    {
        if (_started)
            return true;

        var items = new List<PhotinoTrayMenuItem>(menu.Count);

        for (var index = 0; index < menu.Count; index++)
        {
            var item = menu[index];

            items.Add(new PhotinoTrayMenuItem
            {
                Id = $"i{index}",
                Label = item.Label,
                SeparatorBefore = item.SeparatorBefore,
                Clicked = () => TrayAction.Invoke(item.Callback)
            });
        }

        _started = PhotinoTray.Show(tooltip, iconPath, items, () => TrayAction.Invoke(onOpen));

        return _started;
    }

    public void Dispose()
    {
        if (!_started)
            return;

        PhotinoTray.Hide();
        _started = false;
    }
}
