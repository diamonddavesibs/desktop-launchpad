using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace DesktopLaunchpad.Cards;

/// <summary>
/// Looks for a browser tab that already shows a website and brings it to the front.
/// Windows has no API that lists browser tabs, so this reads the browser's own
/// window through UI Automation (the accessibility interface screen readers use).
/// Only the current tab's address can be read, so other tabs are selected one by one in
/// the background (likely ones first, judged by title) and their address checked.
/// Works with Chrome, Edge, Brave, Opera, Vivaldi and Firefox, whichever browser the card uses.
/// </summary>
public static class BrowserTabSwitcher
{
    /// <summary>Longest time to spend looking before opening the site normally instead.</summary>
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(6);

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
    /// Finds an open tab for <paramref name="url"/> and switches to it. Returns false if there's
    /// none, or if looking takes too long; any tab it tried along the way is put back.
    /// </summary>
    public static bool TrySwitchTo(string url, string? browser, string? tabTitle, string? cardTitle)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return false;

        var target = new Target(StripWww(uri.Host), uri.AbsolutePath.TrimEnd('/'));
        var processNames = ProcessNamesFor(browser);
        var hints = TitleHints(target.Host, target.Path, tabTitle, cardTitle);
        var trustTitle = !string.IsNullOrWhiteSpace(tabTitle);

        // UI Automation is a cross-process call that can stall on a busy browser,
        // so search on a worker and give up after the time limit.
        var cancel = new CancellationTokenSource(); // not disposed: a timed-out search may still check it
        var search = Task.Run(() => Search(processNames, target, hints, trustTitle, cancel.Token));

        try
        {
            if (search.Wait(TimeLimit)) return search.Result;
        }
        catch (AggregateException ex)
        {
            Debug.WriteLine($"Tab search failed: {ex.InnerException?.Message}");
            return false;
        }

        // Too slow: open the site normally. The search stops, puts back any tab it tried, and doesn't switch.
        cancel.Cancel();
        return false;
    }

    // ----- Finding the tab -----

    private static readonly Regex SearchResults = new(
        @"[-–—|]\s*(Google Search|Bing|DuckDuckGo|Yahoo Search|Search)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Gmail titles look like "Inbox - me@example.com - Gmail", or "... - Company Mail" for work accounts.</summary>
    private static readonly Regex MailTitle = new(
        @"\S+@\S+\.\S+\s+[-–—]\s+.*Mail\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// What an open tab's address must look like: the same site, and inside the card's path,
    /// so a card for mail.google.com/mail/u/1 only matches that Gmail account and a card for
    /// one GitHub repo doesn't match another.
    /// </summary>
    private sealed record Target(string Host, string Path)
    {
        public bool Matches(Uri? address)
        {
            if (address is null || !string.Equals(StripWww(address.Host), Host, StringComparison.OrdinalIgnoreCase))
                return false;
            if (Path.Length == 0) return true;
            var path = address.AbsolutePath.TrimEnd('/');
            return path.Equals(Path, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(Path + "/", StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class WindowScan
    {
        public required IntPtr Handle { get; init; }
        public AutomationElement? AddressBar { get; set; }
        public List<AutomationElement> Tabs { get; } = new();
        public AutomationElement? OriginalTab { get; set; }
        public bool Changed { get; set; }
    }

    private static bool Search(HashSet<string> processNames, Target target, List<Regex> hints, bool trustTitle, CancellationToken cancel)
    {
        var scans = new List<WindowScan>();
        try
        {
            // Front-most windows first, so the most recently used match wins.
            foreach (var hwnd in BrowserWindows(processNames))
            {
                if (cancel.IsCancellationRequested) return false;
                var scan = new WindowScan { Handle = hwnd };
                try
                {
                    Walk(AutomationElement.FromHandle(hwnd), scan, 0, new int[1]);
                    scan.OriginalTab = scan.Tabs.FirstOrDefault(IsSelected);
                }
                catch (Exception ex) when (IsGone(ex))
                {
                    continue; // window closed or browser busy
                }

                // Best: a window is already showing the site. Just bring it forward.
                if (target.Matches(ReadAddress(scan)))
                {
                    if (cancel.IsCancellationRequested) return false;
                    BringToFront(hwnd);
                    return true;
                }
                scans.Add(scan);
            }

            // Next, look at the other tabs: those whose title names the site first, then the rest.
            // Only the current tab's address can be read, so each one is selected in turn (in the
            // background) and its address checked.
            var likely = new List<(WindowScan Scan, AutomationElement Tab)>();
            var others = new List<(WindowScan Scan, AutomationElement Tab)>();
            foreach (var scan in scans)
            {
                foreach (var tab in scan.Tabs)
                {
                    if (ReferenceEquals(tab, scan.OriginalTab)) continue;
                    var name = NameOf(tab);
                    var named = !SearchResults.IsMatch(name)
                        && (hints.Any(h => h.IsMatch(name)) || (target.Host == "mail.google.com" && MailTitle.IsMatch(name)));
                    (named ? likely : others).Add((scan, tab));
                }
            }

            foreach (var (scan, tab) in likely.Concat(others))
            {
                if (cancel.IsCancellationRequested) break;
                var named = likely.Contains((scan, tab));

                if (scan.AddressBar is null || (trustTitle && named))
                {
                    // Can't read this browser's address bar (or the card says which title to trust): go by title.
                    if (!named) continue;
                    if (cancel.IsCancellationRequested) break;
                    var selected = TrySelect(tab);
                    BringToFront(scan.Handle);
                    if (!selected) TryClick(tab);
                    return true;
                }

                var before = ReadAddressText(scan);
                if (!TrySelect(tab)) continue;
                scan.Changed = true;
                var address = WaitForAddress(scan, before, cancel);
                if (target.Matches(address) && !cancel.IsCancellationRequested)
                {
                    scan.Changed = false; // keep this tab
                    BringToFront(scan.Handle);
                    return true;
                }
            }
            return false;
        }
        finally
        {
            // Put back the tab each window was showing if we switched it and didn't find the site there.
            foreach (var scan in scans.Where(s => s.Changed && s.OriginalTab is not null))
                TrySelect(scan.OriginalTab!);
        }
    }

    /// <summary>Waits briefly for the address bar to show the newly selected tab's address.</summary>
    private static Uri? WaitForAddress(WindowScan scan, string? before, CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();
        string? text = before;
        while (clock.ElapsedMilliseconds < 600 && !cancel.IsCancellationRequested)
        {
            Thread.Sleep(40);
            text = ReadAddressText(scan);
            if (text != before) break;
        }
        return ParseAddress(text);
    }

    private static bool IsSelected(AutomationElement tab)
    {
        try
        {
            return tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var p) && ((SelectionItemPattern)p).Current.IsSelected;
        }
        catch (Exception ex) when (IsGone(ex)) { return false; }
    }

    private static string NameOf(AutomationElement element)
    {
        try { return element.Current.Name ?? ""; }
        catch (Exception ex) when (IsGone(ex)) { return ""; }
    }

    private static bool IsGone(Exception ex) =>
        ex is ElementNotAvailableException or COMException or InvalidOperationException;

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
        if (type == ControlType.Edit)
        {
            // The first box with a web address in it is the address bar.
            if (scan.AddressBar is null && ParseAddress(ValueOf(element)) is not null) scan.AddressBar = element;
            return;
        }

        var walker = TreeWalker.ControlViewWalker;
        for (var child = walker.GetFirstChild(element); child is not null; child = walker.GetNextSibling(child))
            Walk(child, scan, depth + 1, visited);
    }

    private static string? ValueOf(AutomationElement edit)
    {
        try
        {
            return edit.TryGetCurrentPattern(ValuePattern.Pattern, out var p) ? ((ValuePattern)p).Current.Value : null;
        }
        catch (Exception ex) when (IsGone(ex)) { return null; }
    }

    private static string? ReadAddressText(WindowScan scan) => scan.AddressBar is null ? null : ValueOf(scan.AddressBar);

    private static Uri? ReadAddress(WindowScan scan) => ParseAddress(ReadAddressText(scan));

    private static Uri? ParseAddress(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Contains(' ')) return null;

        // Chrome and Edge hide "https://" in the address bar.
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Contains('.') ? uri : null;
    }

    /// <summary>Phrases that identify the site in a tab title, as whole-word patterns.</summary>
    private static List<Regex> TitleHints(string host, string path, string? tabTitle, string? cardTitle)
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
            // The last part of the address, such as the repo name in github.com/me/my-repo.
            var lastPart = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (lastPart is { Length: >= 4 } && !lastPart.All(char.IsDigit)) phrases.Add(Uri.UnescapeDataString(lastPart));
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
            // The site may be open in any browser, not just the one Windows calls the default.
            names.UnionWith(BrowserProcesses.Values);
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
