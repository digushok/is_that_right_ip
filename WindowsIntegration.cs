using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Win32;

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
