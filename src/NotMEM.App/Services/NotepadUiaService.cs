using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using NotMEM.App.Interop;
using NotMEM.Core.Models;
using NotMEM.Core.Services;

namespace NotMEM.App.Services;

public sealed record NotepadTabInfo(
    string TabTitle,
    bool IsModified,
    bool IsSelected);

public sealed record NotepadSelectionInfo(
    string SelectedText,
    RectD? ScreenBoundsDip,
    RectD? CaretBoundsDip);

public sealed record BlinkHighlightBox(
    BlinkLink Link,
    RectD ScreenBoundsDip);

public static class NotepadUiaService
{
    public static List<NotepadTabInfo> GetOpenTabs(IntPtr notepadHwnd)
    {
        var results = new List<NotepadTabInfo>();
        if (notepadHwnd == IntPtr.Zero || !NativeMethods.IsWindow(notepadHwnd))
            return results;

        try
        {
            var root = AutomationElement.FromHandle(notepadHwnd);
            if (root is null)
                return results;

            var tabItems = root.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));

            foreach (AutomationElement tab in tabItems)
            {
                var rawName = tab.Current.Name;
                if (string.IsNullOrWhiteSpace(rawName))
                    continue;

                var (cleanTitle, isModified) = ParseTabAutomationName(rawName);
                if (string.IsNullOrWhiteSpace(cleanTitle))
                    continue;

                bool isSelected = false;
                if (tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var patObj) &&
                    patObj is SelectionItemPattern sip)
                {
                    isSelected = sip.Current.IsSelected;
                }

                results.Add(new NotepadTabInfo(cleanTitle, isModified, isSelected));
            }
        }
        catch
        {
        }

        return results;
    }

    public static bool TryActivateTab(IntPtr notepadHwnd, string targetTabName)
    {
        if (notepadHwnd == IntPtr.Zero || !NativeMethods.IsWindow(notepadHwnd) || string.IsNullOrWhiteSpace(targetTabName))
            return false;

        try
        {
            var root = AutomationElement.FromHandle(notepadHwnd);
            if (root is null)
                return false;

            var tabItems = root.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));

            var targetClean = NormalizeToken(targetTabName);
            var targetStem = NormalizeToken(System.IO.Path.GetFileNameWithoutExtension(targetClean));

            AutomationElement? bestMatch = null;
            foreach (AutomationElement tab in tabItems)
            {
                var (tabTitle, _) = ParseTabAutomationName(tab.Current.Name);
                var candidateClean = NormalizeToken(tabTitle);
                var candidateStem = NormalizeToken(System.IO.Path.GetFileNameWithoutExtension(candidateClean));

                if (string.Equals(candidateClean, targetClean, StringComparison.OrdinalIgnoreCase))
                {
                    bestMatch = tab;
                    break;
                }

                if (bestMatch is null && !string.IsNullOrEmpty(targetStem) &&
                    string.Equals(candidateStem, targetStem, StringComparison.OrdinalIgnoreCase))
                {
                    bestMatch = tab;
                }
            }

            if (bestMatch is null)
                return false;

            if (bestMatch.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var patObj) &&
                patObj is SelectionItemPattern sip)
            {
                NativeMethods.RestoreAndActivateWindow(notepadHwnd);
                sip.Select();
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    public static NotepadSelectionInfo GetSelectionInfo(IntPtr notepadHwnd, IntPtr activeEditorHwnd)
    {
        if (notepadHwnd == IntPtr.Zero || !NativeMethods.IsWindow(notepadHwnd))
            return new NotepadSelectionInfo(string.Empty, null, null);

        try
        {
            var root = AutomationElement.FromHandle(notepadHwnd);
            if (root is not null)
            {
                var doc = root.FindFirst(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));

                if (doc is not null &&
                    doc.TryGetCurrentPattern(TextPattern.Pattern, out var tpObj) &&
                    tpObj is TextPattern tp)
                {
                    var ranges = tp.GetSelection();
                    if (ranges.Length > 0)
                    {
                        var range = ranges[0];
                        var text = (range.GetText(512) ?? string.Empty).Trim();

                        RectD? rectDip = null;
                        try
                        {
                            var rects = range.GetBoundingRectangles();
                            if (rects.Length > 0)
                            {
                                uint dpi = NativeMethods.GetDpiForWindow(notepadHwnd);
                                if (dpi == 0) dpi = 96;
                                double scale = 96.0 / dpi;

                                var r = rects[0];
                                if (!r.IsEmpty && r.Width >= 0 && r.Height >= 0)
                                {
                                    rectDip = new RectD(r.Left * scale, r.Top * scale, r.Width * scale, r.Height * scale);
                                }
                            }
                        }
                        catch
                        {
                        }

                        if (!string.IsNullOrEmpty(text))
                            return new NotepadSelectionInfo(text, rectDip, rectDip);

                        return new NotepadSelectionInfo(string.Empty, null, rectDip);
                    }
                }
            }
        }
        catch
        {
        }

        // Fallback via EM_GETSEL + WM_GETTEXT
        if (activeEditorHwnd != IntPtr.Zero && NativeMethods.IsWindow(activeEditorHwnd))
        {
            try
            {
                var sel = NativeMethods.SendMessageGetSel(activeEditorHwnd);
                int start = sel & 0xFFFF;
                int end = (sel >> 16) & 0xFFFF;
                if (end > start && end - start <= 512)
                {
                    var fullText = NativeMethods.ReadControlText(activeEditorHwnd);
                    if (!string.IsNullOrEmpty(fullText) && end <= fullText.Length)
                    {
                        var slice = fullText[start..end].Trim();
                        if (!string.IsNullOrEmpty(slice))
                            return new NotepadSelectionInfo(slice, null, null);
                    }
                }
            }
            catch
            {
            }
        }

        return new NotepadSelectionInfo(string.Empty, null, null);
    }

    public static List<BlinkHighlightBox> FindVisibleBlinkHighlights(IntPtr notepadHwnd, IReadOnlyList<BlinkLink> links)
    {
        var results = new List<BlinkHighlightBox>();
        if (notepadHwnd == IntPtr.Zero || links.Count == 0 || !NativeMethods.IsWindow(notepadHwnd))
            return results;

        try
        {
            var root = AutomationElement.FromHandle(notepadHwnd);
            if (root is null)
                return results;

            var doc = root.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));

            if (doc is null ||
                !doc.TryGetCurrentPattern(TextPattern.Pattern, out var tpObj) ||
                tpObj is not TextPattern tp)
            {
                return results;
            }

            uint dpi = NativeMethods.GetDpiForWindow(notepadHwnd);
            if (dpi == 0) dpi = 96;
            double scale = 96.0 / dpi;

            var visibleRanges = tp.GetVisibleRanges();
            if (visibleRanges is null || visibleRanges.Length == 0)
                return results;

            foreach (var link in links)
            {
                var keyword = link.Keyword.Trim();
                if (string.IsNullOrEmpty(keyword))
                    continue;

                foreach (var vis in visibleRanges)
                {
                    var searchRange = vis.Clone();
                    int matchGuard = 0;

                    while (matchGuard++ < 25)
                    {
                        var match = searchRange.FindText(keyword, backward: false, ignoreCase: true);
                        if (match is null)
                            break;

                        try
                        {
                            var rects = match.GetBoundingRectangles();
                            foreach (var r in rects)
                            {
                                if (!r.IsEmpty && r.Width > 1 && r.Height > 1)
                                {
                                    results.Add(new BlinkHighlightBox(
                                        link,
                                        new RectD(r.Left * scale, r.Top * scale, r.Width * scale, r.Height * scale)));
                                }
                            }
                        }
                        catch
                        {
                        }

                        // Advance search range start past this match
                        try
                        {
                            searchRange.MoveEndpointByRange(
                                TextPatternRangeEndpoint.Start,
                                match,
                                TextPatternRangeEndpoint.End);
                            if (searchRange.CompareEndpoints(
                                    TextPatternRangeEndpoint.Start,
                                    searchRange,
                                    TextPatternRangeEndpoint.End) >= 0)
                            {
                                break;
                            }
                        }
                        catch
                        {
                            break;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        return results;
    }

    public static (string CleanTitle, bool IsModified) ParseTabAutomationName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return (string.Empty, false);

        var s = rawName.Trim();
        bool isModified = false;

        string[] modSuffixes = [". Modified.", " Modified.", ". มีการแก้ไข."];
        foreach (var suffix in modSuffixes)
        {
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                s = s[..^suffix.Length];
                isModified = true;
                break;
            }
        }

        if (!isModified)
        {
            string[] unmodSuffixes = [". Unmodified.", " Unmodified.", ". ไม่มีการแก้ไข."];
            foreach (var suffix in unmodSuffixes)
            {
                if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    s = s[..^suffix.Length];
                    break;
                }
            }
        }

        return (NormalizeToken(s), isModified);
    }

    private static string NormalizeToken(string s) =>
        s.Trim().TrimStart('*').Trim(' ', '\t', '\u00A0', '\u200E', '\u200F');
}
