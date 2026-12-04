using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal sealed class LauncherTray : ApplicationContext
{
    private readonly LauncherWindow window;
    private readonly EventWaitHandle openEvent;
    private readonly RegisteredWaitHandle openWait;
    private readonly ContextMenuStrip menu = new ContextMenuStrip();
    private readonly NotifyIcon icon;
    private readonly bool fromSignIn;
    private readonly bool showWindow;

    internal LauncherTray(LauncherWindow window, string eventName, bool fromSignIn, bool showWindow)
    {
        this.window = window;
        this.fromSignIn = fromSignIn;
        this.showWindow = showWindow;
        // A native handle lets the tray and a second launch activate the window without showing it first.
        GC.KeepAlive(window.Handle);
        window.FormClosed += WindowClosed;
        menu.Items.Add("Открыть IP-лаунчер", null, delegate { OpenWindow(); });
        menu.Items.Add("Выход", null, delegate { window.Close(); });
        icon = new NotifyIcon { Icon = Program.AppIcon, Text = "IP-лаунчер", ContextMenuStrip = menu, Visible = true };
        icon.DoubleClick += delegate { OpenWindow(); };

        openEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
        openWait = ThreadPool.RegisterWaitForSingleObject(openEvent, QueueOpen, null, Timeout.Infinite, false);
        Application.Idle += Initialize;
    }

    internal static bool RequestOpen(string eventName)
    {
        EventWaitHandle signal;
        if (!EventWaitHandle.TryOpenExisting(eventName, out signal))
            return false;
        using (signal)
            return signal.Set();
    }

    private void Initialize(object sender, EventArgs args)
    {
        Application.Idle -= Initialize;
        if (showWindow)
            OpenWindow();
        if (fromSignIn)
            window.RunStartupRules();
    }

    private void QueueOpen(object state, bool timedOut)
    {
        try { window.BeginInvoke(new Action(OpenWindow)); }
        catch (InvalidOperationException) { }
    }

    private void OpenWindow()
    {
        if (window.IsDisposed || window.Disposing)
            return;
        window.Show();
        if (window.WindowState == FormWindowState.Minimized)
            window.WindowState = FormWindowState.Normal;
        window.Activate();
    }

    private void WindowClosed(object sender, FormClosedEventArgs args)
    {
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Application.Idle -= Initialize;
            window.FormClosed -= WindowClosed;
            openWait.Unregister(null);
            openEvent.Dispose();
            icon.Dispose();
            menu.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class AppIcons : IDisposable
{
    private readonly ImageList images = new ImageList
    {
        ImageSize = new Size(20, 20), ColorDepth = ColorDepth.Depth32Bit
    };
    private readonly Dictionary<string, int> indexes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    internal AppIcons(ListView list)
    {
        list.SmallImageList = images;
        images.Images.Add(SystemIcons.Application);
        // Create the native list before adding disposable file icons.
        GC.KeepAlive(images.Handle);
    }

    internal int ForPath(string path)
    {
        if (String.IsNullOrEmpty(path))
            return 0;
        int index;
        if (indexes.TryGetValue(path, out index))
            return index;
        try
        {
            if (File.Exists(path))
                using (var icon = Icon.ExtractAssociatedIcon(path))
                    if (icon != null)
                    {
                        index = images.Images.Count;
                        images.Images.Add(icon);
                    }
        }
        catch (ArgumentException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        indexes.Add(path, index);
        return index;
    }

    public void Dispose() { images.Dispose(); }
}

internal sealed class WindowsStartup
{
    private readonly string keyPath;
    private const string ValueName = "IpLaunch";
    internal const string Argument = "--windows-startup";

    internal WindowsStartup(string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Run")
    {
        this.keyPath = keyPath;
    }

    internal string Command
    {
        get { return "\"" + Application.ExecutablePath + "\" " + Argument; }
    }

    internal string Read()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(keyPath))
            return key == null ? null : key.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    internal void Set(bool enabled)
    {
        if (enabled && Command.Length > 260)
            throw new IOException("Переместите лаунчер в папку с более коротким путём и включите автозапуск снова.");
        using (var key = enabled ? Registry.CurrentUser.CreateSubKey(keyPath) : Registry.CurrentUser.OpenSubKey(keyPath, true))
        {
            if (enabled)
            {
                if (key == null)
                    throw new IOException("Windows не разрешила сохранить автозапуск.");
                key.SetValue(ValueName, Command, RegistryValueKind.String);
            }
            else if (key != null)
                key.DeleteValue(ValueName, false);
        }
    }
}

internal static class StartupRules
{
    internal static string Run(IEnumerable<LaunchRule> rules, Func<System.Net.IPAddress> lookup)
    {
        int started = 0;
        var failures = new List<string>();
        foreach (var rule in rules.Where(rule => rule.StartOnSignIn))
        {
            try
            {
                rule.Start(lookup);
                started++;
            }
            catch (Exception error)
            {
                failures.Add(rule.Name + ": " + error.Message.Replace(Environment.NewLine, " "));
            }
        }
        var summary = "Автозапуск. Запущено: " + started + ", пропущено: " + failures.Count + ".";
        return failures.Count == 0 ? summary : summary + " " + failures[0];
    }
}
