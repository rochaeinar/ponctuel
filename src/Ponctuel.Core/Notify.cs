using System.Security;
using System.Text;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Ponctuel.Core;

public sealed record ToastButton(string Label, string Uri);

/// <summary>
/// Native WinRT toasts under our own AppUserModelID (plan §6). Buttons use the ponctuel:// URI scheme (protocol
/// activation), not a COM activator. Persistent toasts use scenario="reminder" so they stay on screen.
/// If toasts fail, <see cref="Fallback"/> lets the agent show a tray balloon instead.
/// </summary>
public sealed class Notifier
{
    public const string Aumid = "Ponctuel.Agent";
    public const string Group = "ponctuel";
    readonly ForensicLog _log;

    public Notifier(ForensicLog log) => _log = log;

    public event Action<string, string>? Fallback;

    public void Show(string tag, string title, string body, bool persistent = false, bool silent = false, params ToastButton[] buttons)
    {
        try
        {
            var xml = new StringBuilder();
            xml.Append($"<toast activationType=\"protocol\" launch=\"ponctuel://status\"{(persistent && buttons.Length > 0 ? " scenario=\"reminder\"" : "")}>");
            xml.Append($"<visual><binding template=\"ToastGeneric\"><text>{Esc(title)}</text><text>{Esc(body)}</text></binding></visual>");
            if (buttons.Length > 0)
            {
                xml.Append("<actions>");
                foreach (var b in buttons)
                    xml.Append($"<action content=\"{Esc(b.Label)}\" activationType=\"protocol\" arguments=\"{Esc(b.Uri)}\"/>");
                xml.Append("</actions>");
            }
            xml.Append(silent ? "<audio silent=\"true\"/>" : "");
            xml.Append("</toast>");

            var doc = new XmlDocument();
            doc.LoadXml(xml.ToString());
            var toast = new ToastNotification(doc) { Tag = Tag(tag), Group = Group, SuppressPopup = silent };
            ToastNotificationManager.CreateToastNotifier(Aumid).Show(toast);
        }
        catch (Exception ex)
        {
            _log.Write("TOAST_FAIL", $"{ex.Message}; fallback a globo de bandeja");
            Fallback?.Invoke(title, body);
        }
    }

    public void Remove(string tag)
    {
        try { ToastNotificationManager.History.Remove(Tag(tag), Group, Aumid); }
        catch { }
    }

    static string Tag(string tag) => tag.Length > 64 ? tag[..64] : tag;
    static string Esc(string s) => SecurityElement.Escape(s) ?? "";
}

/// <summary>Per-user registration: AUMID for toasts and the ponctuel:// URI scheme. Idempotent, HKCU only.</summary>
public static class Registration
{
    public static void Register(string agentExe, string? iconPath)
    {
        using (var aumid = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{Notifier.Aumid}"))
        {
            aumid.SetValue("DisplayName", "Ponctuel");
            if (iconPath is not null && File.Exists(iconPath)) aumid.SetValue("IconUri", iconPath);
            aumid.SetValue("IconBackgroundColor", "FF1E7F4F");
        }
        using (var scheme = Registry.CurrentUser.CreateSubKey(@"Software\Classes\ponctuel"))
        {
            scheme.SetValue("", "URL:Ponctuel");
            scheme.SetValue("URL Protocol", "");
            using var cmd = scheme.CreateSubKey(@"shell\open\command");
            cmd.SetValue("", $"\"{agentExe}\" \"%1\"");
        }
    }

    public static void Unregister()
    {
        Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\AppUserModelId\{Notifier.Aumid}", false);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\ponctuel", false);
    }

    public static string? RegisteredAgent()
    {
        using var cmd = Registry.CurrentUser.OpenSubKey(@"Software\Classes\ponctuel\shell\open\command");
        var value = cmd?.GetValue("") as string;
        return value?.Split('"', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
    }

    public static bool AumidRegistered()
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"Software\Classes\AppUserModelId\{Notifier.Aumid}");
        return key is not null;
    }
}
