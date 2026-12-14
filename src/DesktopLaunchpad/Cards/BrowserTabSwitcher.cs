using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Microsoft.Win32;

namespace DesktopLaunchpad.Cards;

/// <summary>
/// Looks for a browser tab that already shows a website and brings it to the front.
/// Windows has no API that lists browser tabs, so this reads the browser's own
/// window through UI Automation (the accessibility interface screen readers use):
/// the address bar of each window's current tab, and the titles in the tab strip.
/// Works with Chrome, Edge, Brave, Opera, Vivaldi and Firefox.
/// </summary>
public static class BrowserTabSwitcher
{
    /// <summary>Longest time to spend looking before opening the site normally instead.</summary>
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(2.5);

    private const int MaxDepth = 16;
    private const int MaxNodesPerWindow = 1500;

    private static readonly Dictionary<string, string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "chrome",
        ["edge"] = "msedge",
        ["firefox"] = "firefox",
        ["brave"] = "brave",
        ["opera"] = "opera",
        ["vivaldi"] = "vivaldi",
    };

    /// <summary>
    /// Words that appear in the tab title of sites whose address alone doesn't say what they are,
    /// such as the many Google and Microsoft apps.
    /// </summary>
    private static readonly Dictionary<string, string> KnownTabTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mail.google.com"] = "Gmail",
        ["calendar.google.com"] = "Google Calendar",
        ["drive.google.com"] = "Google Drive",
        ["keep.google.com"] = "Google Keep",
        ["photos.google.com"] = "Google Photos",
        ["meet.google.com"] = "Google Meet",
        ["chat.google.com"] = "Google Chat",
        ["contacts.google.com"] = "Google Contacts",
        ["voice.google.com"] = "Voice",
        ["maps.google.com"] = "Google Maps",
        ["outlook.live.com"] = "Outlook",
        ["outlook.office.com"] = "Outlook",
        ["outlook.office365.com"] = "Outlook",
        ["teams.microsoft.com"] = "Microsoft Teams",
        ["teams.live.com"] = "Microsoft Teams",
        ["onedrive.live.com"] = "OneDrive",
        ["web.whatsapp.com"] = "WhatsApp",
        ["music.youtube.com"] = "YouTube Music",
        ["open.spotify.com"] = "Spotify",
        ["chatgpt.com"] = "ChatGPT",
        ["claude.ai"] = "Claude",
    };

    /// <summary>Site names too broad to identify one app on their own.</summary>
    private static readonly HashSet<string> GenericSiteNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "google", "microsoft", "live", "office", "office365", "sharepoint", "apple", "icloud", "amazon", "yahoo",
    };

    /// <summary>
    /// Finds an open tab for <paramref name="url"/> in the browser the card uses and switches to it.
    /// Returns false (without side effects) if there's none, or if looking takes too long.
    /// </summary>
    public static bool TrySwitchTo(string url, string? browser, string? tabTitle, string? cardTitle)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return false;

        var processNames = ProcessNamesFor(browser);
        var host = StripWww(uri.Host);
        var hints = TitleHints(host, tabTitle, cardTitle);

        // UI Automation is a cross-process call that can stall on a busy browser,
        // so search on a worker and give up after the time limit.
        var cancelled = 0;
        var search = Task.Run(() =>
        {
            var match = FindTab(processNames, host, hints);
            if (match is null || Volatile.Read(ref cancelled) == 1) return false;
            return Activate(match);
        });

        try
        {
            if (search.Wait(TimeLimit)) return search.Result;
        }
        catch (AggregateException ex)
        {
            Debug.WriteLine($"Tab search failed: {ex.InnerException?.Message}");
            return false;
        }

        // Too slow: open the site normally, and make sure a late result doesn't also switch tabs.
        Interlocked.Exchange(ref cancelled, 1);
        return false;
    }

    // ----- Finding the tab -----

    private static readonly Regex SearchResults = new(
        @"[-–—|]\s*(Google Search|Bing|DuckDuckGo|Yahoo Search|Search)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private sealed record TabMatch(IntPtr Window, AutomationElement? Tab);

    private sealed class WindowScan
    {
        public required IntPtr Handle { get; init; }
        public string? CurrentHost { get; set; }
        public List<AutomationElement> Tabs { get; } = new();
    }

    private static TabMatch? FindTab(HashSet<string> processNames, string host, List<Regex> hints)
    {
        var clock = Stopwatch.StartNew();
        var scans = new List<WindowScan>();

        // Front-most windows first, so the most recently used match wins.
        foreach (var hwnd in BrowserWindows(processNames))
        {
            if (clock.Elapsed > TimeLimit) break;
            var scan = new WindowScan { Handle = hwnd };
            try
            {
                Walk(AutomationElement.FromHandle(hwnd), scan, 0, new int[1]);
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException)
            {
                continue; // window closed or browser busy
            }

            // Best: the address bar shows exactly this site. Nothing to select, just bring the window forward.
            if (scan.CurrentHost is not null && string.Equals(scan.CurrentHost, host, StringComparison.OrdinalIgnoreCase))
                return new TabMatch(hwnd, null);

            scans.Add(scan);
        }

        // Otherwise: a tab whose title names the site.
        if (hints.Count == 0) return null;
        foreach (var scan in scans)
        {
            foreach (var tab in scan.Tabs)
            {
                string name;
                try { name = tab.Current.Name ?? ""; }
                catch (ElementNotAvailableException) { continue; }
                if (SearchResults.IsMatch(name)) continue; // "gmail - Google Search" isn't Gmail
                if (hints.Any(h => h.IsMatch(name))) return new TabMatch(scan.Handle, tab);
            }
        }
        return null;
    }

    /// <summary>
    /// Walks the browser's own controls (tab strip, toolbar, address bar), skipping web page
    /// content, which can be huge and would make the search slow.
    /// </summary>
    private static void Walk(AutomationElement element, WindowScan scan, int depth, int[] visited)
    {
        if (depth > MaxDepth || ++visited[0] > MaxNodesPerWindow) return;

        var type = element.Current.ControlType;
        if (type == ControlType.Document) return;
        if (type == ControlType.TabItem)
        {
            scan.Tabs.Add(element);
            return;
        }
        if (type == ControlType.Edit && scan.CurrentHost is null)
        {
            scan.CurrentHost = HostFromAddressBar(element);
            return;
        }

        var walker = TreeWalker.ControlViewWalker;
        for (var child = walker.GetFirstChild(element); child is not null; child = walker.GetNextSibling(child))
            Walk(child, scan, depth + 1, visited);
    }

    private static string? HostFromAddressBar(AutomationElement edit)
    {
        if (!edit.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)) return null;
        var text = ((ValuePattern)pattern).Current.Value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Contains(' ')) return null;

        // Chrome and Edge hide "https://" in the address bar.
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Contains('.')
            ? StripWww(uri.Host)
            : null;
    }

    /// <summary>Phrases that identify the site in a tab title, as whole-word patterns.</summary>
    private static List<Regex> TitleHints(string host, string? tabTitle, string? cardTitle)
    {
        var phrases = new List<string>();
        if (!string.IsNullOrWhiteSpace(tabTitle))
        {
            phrases.Add(tabTitle.Trim()); // the user said exactly what to look for
        }
        else
        {
            if (KnownTabTitles.TryGetValue(host, out var known)) phrases.Add(known);
            if (SiteName(host) is string site) phrases.Add(site);
            if (!string.IsNullOrWhiteSpace(cardTitle) && cardTitle.Trim().Length >= 3 && !cardTitle.Contains("://"))
                phrases.Add(cardTitle.Trim());
        }

        return phrases
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => new Regex($@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(p)}(?![\p{{L}}\p{{N}}])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .ToList();
    }

    /// <summary>"github" for github.com, "bbc" for bbc.co.uk; null for broad names like google.</summary>
    private static string? SiteName(string host)
    {
        var labels = host.Split('.');
        if (labels.Length < 2) return null;
        var index = labels.Length - 2;
        // Country domains like co.uk / com.au.
        if (labels.Length >= 3 && labels[^1].Length == 2 && labels[^2].Length <= 3) index = labels.Length - 3;
        var name = labels[index];
        return name.Length >= 3 && !GenericSiteNames.Contains(name) ? name : null;
    }

    private static string StripWww(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;

    // ----- Which browser -----

    private static HashSet<string> ProcessNamesFor(string? browser)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        browser = browser?.Trim();

        if (string.IsNullOrEmpty(browser) || browser.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            if (DefaultBrowserProcess() is string process) names.Add(process);
            else names.UnionWith(BrowserProcesses.Values); // unknown default: look in all of them
        }
        else if (BrowserProcesses.TryGetValue(browser, out var known))
        {
            names.Add(known);
        }
        else
        {
            names.Add(Path.GetFileNameWithoutExtension(Environment.ExpandEnvironmentVariables(browser)));
        }
        return names;
    }

    /// <summary>The process name of the browser Windows opens web links in, if it's one we know.</summary>
    private static string? DefaultBrowserProcess()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
        var progId = key?.GetValue("ProgId") as string ?? "";

        if (progId.StartsWith("ChromeHTML", StringComparison.OrdinalIgnoreCase)) return "chrome";
        if (progId.StartsWith("MSEdge", StringComparison.OrdinalIgnoreCase)) return "msedge";
        if (progId.StartsWith("Firefox", StringComparison.OrdinalIgnoreCase)) return "firefox";
        if (progId.StartsWith("Brave", StringComparison.OrdinalIgnoreCase)) return "brave";
        if (progId.StartsWith("Opera", StringComparison.OrdinalIgnoreCase)) return "opera";
        if (progId.StartsWith("Vivaldi", StringComparison.OrdinalIgnoreCase)) return "vivaldi";
        return null;
    }

    private static List<IntPtr> BrowserWindows(HashSet<string> processNames)
    {
        var windows = new List<IntPtr>();
        var processNameById = new Dictionary<uint, string?>();

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindowTextLength(hwnd) == 0) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (!processNameById.TryGetValue(pid, out var name))
            {
                try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; }
                catch (ArgumentException) { name = null; }
                catch (InvalidOperationException) { name = null; }
                processNameById[pid] = name;
            }
            if (name is not null && processNames.Contains(name)) windows.Add(hwnd);
            return true;
        }, IntPtr.Zero);

        return windows;
    }

    // ----- Switching to it -----

    private static bool Activate(TabMatch match)
    {
        var selected = match.Tab is null || TrySelect(match.Tab);
        BringToFront(match.Window);
        if (!selected && match.Tab is not null) selected = TryClick(match.Tab);
        return selected;
    }

    private static bool TrySelect(AutomationElement tab)
    {
        try
        {
            if (tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection))
            {
                ((SelectionItemPattern)selection).Select();
                return true;
            }
            if (tab.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
            {
                ((InvokePattern)invoke).Invoke();
                return true;
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
        {
        }
        return false;
    }

    /// <summary>Last resort: click the tab, then put the mouse pointer back where it was.</summary>
    private static bool TryClick(AutomationElement tab)
    {
        try
        {
            if (!tab.TryGetClickablePoint(out var point)) return false;
            GetCursorPos(out var original);
            SetCursorPos((int)point.X, (int)point.Y);
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, IntPtr.Zero);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, IntPtr.Zero);
            SetCursorPos(original.X, original.Y);
            return true;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            return false;
        }
    }

    private static void BringToFront(IntPtr hwnd)
    {
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        if (SetForegroundWindow(hwnd)) return;

        // Windows only lets the app the user last interacted with change the foreground window.
        // A tap of Alt counts as interaction, which lets the switch through.
        keybd_event(VK_MENU, 0, 0, IntPtr.Zero);
        keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, IntPtr.Zero);
        SetForegroundWindow(hwnd);
    }

    // ----- Win32 -----

    private const int SW_RESTORE = 9;
    private const byte VK_MENU = 0x12;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, IntPtr extraInfo);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, IntPtr extraInfo);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
}
