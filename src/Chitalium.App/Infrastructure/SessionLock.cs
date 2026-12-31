using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Chitalium.App.ViewModels;
using Chitalium.App.Views;
using Chitalium.Core;
using Chitalium.Services;
using Microsoft.Extensions.Logging;

namespace Chitalium.App.Infrastructure;

/// <summary>
/// Заключва програмата, когато входът е с парола и компютърът не е използван зададеното време.
/// Мери се бездействието на целия компютър (клавиатура и мишка), а не само на CHITALIUM: докато служителят
/// пише документа в Word, програмата не се заключва.
/// </summary>
public sealed class SessionLock(AccessControlService access, UserService users, ICurrentUser currentUser, AuditService audit, ILogger<SessionLock> log)
{
    private DispatcherTimer? _timer;
    private LockWindow? _window;
    private bool _checking;

    public bool IsLocked => _window is not null;

    /// <summary>За тестовете: подменя измерването на бездействието.</summary>
    internal Func<TimeSpan> IdleTime { get; set; } = ReadIdleTime;

    public void Start()
    {
        if (_timer is not null) return;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(10) };
        _timer.Tick += async (_, _) => await CheckAsync();
        _timer.Start();
        Application.Current.SessionEnding += (_, _) => _window?.ForceClose();
    }

    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
    }

    internal async Task CheckAsync()
    {
        if (_checking || IsLocked) return;
        _checking = true;
        var due = false;
        try
        {
            var idle = IdleTime();
            if (idle >= TimeSpan.FromMinutes(1)) // без заявка към базата, докато се работи
                due = AccessControlService.ShouldLock(await access.GetModeAsync(), currentUser.User is not null, IsLocked, await access.GetAutoLockMinutesAsync(), idle);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Проверката за неактивност е неуспешна");
        }
        finally
        {
            _checking = false;
        }
        if (due) Lock(afterInactivity: true);
    }

    /// <summary>Заключва веднага. Връща се чак след отключване или смяна на потребителя.</summary>
    public void Lock(bool afterInactivity)
    {
        if (IsLocked || currentUser.User is not { } user || Application.Current is not App app || app.MainWindow is not MainWindow main) return;
        _ = LogAsync(afterInactivity);

        // Съдържанието на всички прозорци се скрива, но остава в паметта – незаписаното не се губи.
        // Прозорците не се скриват изцяло: Hide() би затворил отворен модален прозорец.
        var hidden = app.Windows.OfType<Window>().Where(w => w.IsVisible).Select(w => w.Content).OfType<UIElement>()
            .Where(c => c.Visibility == Visibility.Visible).ToList();
        foreach (var c in hidden) c.Visibility = Visibility.Hidden;
        var vm = (MainViewModel)main.DataContext;
        var window = _window = new LockWindow(users, user, afterInactivity, vm.ConfirmLeave);
        try
        {
            window.ShowDialog();
        }
        finally
        {
            _window = null;
            if (window.Unlocked)
                foreach (var c in hidden) c.Visibility = Visibility.Visible;
        }
        if (window.SwitchUser) vm.LogoutNow();
    }

    private async Task LogAsync(bool afterInactivity)
    {
        try
        {
            await audit.LogAsync("Заключване на програмата", details: afterInactivity ? "при неактивност" : null);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Заключването не е записано в историята");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    private static TimeSpan ReadIdleTime()
    {
        var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        // Броячът на Windows се превърта на ~49 дни – изваждането без знак остава вярно.
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime)) : TimeSpan.Zero;
    }
}
