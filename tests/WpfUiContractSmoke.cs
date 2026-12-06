using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using ScreenOffTray.SettingsTransport;
using ScreenOffTray.SettingsUi;

internal static class WpfUiContractSmoke
{
    private static int checks;
    private static void Check(bool value, string name)
    {
        checks++;
        if (!value) throw new Exception(name);
    }

    [STAThread]
    private static int Main(string[] args)
    {
        string output = args[0];
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            app.Startup += delegate { Run(output); app.Shutdown(0); };
            app.Run();
            return 0;
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(output, "failure.txt"), ex.ToString());
            return 1;
        }
    }

    private static void Run(string output)
    {
        foreach (bool english in new[] { false, true })
        {
            var window = new SettingsWindow(english, new Size(1366, 768));
            window.SetValues(3, "Ctrl+Alt+F10", english ? "en" : "zh-CN", true, true, true, 60, "light");
            window.SetList(new[] { @"C:\Fixture\app.exe" });
            window.SetSources(new[] { new PlayingSource { Path = @"C:\Fixture\app.exe", Name = "Fixture" } }, true);
            window.SetStatus(english ? "Display ready" : "显示已就绪", "", false);
            window.Show();
            window.UpdateLayout();
            Check(window.Title == "ScreenOffTray", "native caption should show only the application name");

            var minutes = Field<TextBox>(window, "MinutesInput");
            var protectionMinutes = Field<TextBox>(window, "ProtectionMinutesInput");
            var save = Field<Button>(window, "SaveButton");
            var hotkey = Field<TextBox>(window, "HotkeyInput");
            var confirmation = Field<Grid>(window, "CloseConfirmLayer");
            var continueEditing = Field<Button>(window, "ContinueEditingButton");
            var discardAndClose = Field<Button>(window, "DiscardAndCloseButton");
            var swatch = Field<RadioButton>(window, "SwatchLightGlass");

            Check(window.Width == 728 && window.Height == 518, "default window size differs from PR #28");
            Check(hotkey.Height == 30 && hotkey.Padding == new Thickness(9, 5, 9, 5), "hotkey field size differs from PR #28");
            Check(swatch.GroupName == "AppearancePreset", "appearance preset lacks radio semantics");
            var whitelistScroll = Field<StackPanel>(window, "WhitelistRows").Parent as ScrollViewer;
            Check(whitelistScroll != null && whitelistScroll.MaxHeight == 164 &&
                  whitelistScroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto,
                "allowlist lost the PR inner scrollbar");

            minutes.Text = "9999";
            minutes.Focus();
            Field<Button>(window, "Preset10Button").Focus();
            Check(minutes.Text == "1440" && window.Minutes == 1440, "idle minutes were not normalized");
            Field<RadioButton>(window, "PlaybackNav").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            protectionMinutes.Text = "0";
            protectionMinutes.Focus();
            Field<CheckBox>(window, "ProtectionLimitSwitch").Focus();
            Check(protectionMinutes.Text == "1" && window.ProtectionMinutes == 1, "safety timeout was not normalized");
            Field<RadioButton>(window, "GeneralNav").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();

            minutes.Text = "10";
            Check(save.IsEnabled, "draft did not enable save");
            window.Close();
            Check(window.IsVisible && confirmation.Visibility == Visibility.Visible && continueEditing.IsKeyboardFocused,
                "unsaved close confirmation did not appear");
            continueEditing.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(confirmation.Visibility == Visibility.Collapsed, "continue editing did not hide confirmation");
            Field<Button>(window, "CancelButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.Minutes == 3 && !save.IsVisible, "discard did not restore applied values");

            hotkey.Focus();
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(hotkey), 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            hotkey.RaiseEvent(escape);
            Check(escape.Handled && window.IsVisible && !hotkey.IsKeyboardFocused,
                "Escape in shortcut capture closed the window or kept capture active");

            Field<Button>(window, "ResetHotkeyButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            int languageEvents = 0;
            window.LanguageRequested += delegate { languageEvents++; };
            var otherLanguage = Field<RadioButton>(window, english ? "ChineseChoice" : "EnglishChoice");
            otherLanguage.IsChecked = true;
            otherLanguage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.ShortcutEdited && save.IsEnabled && languageEvents == 1,
                "language switch lost the pending shortcut registration");
            Field<Button>(window, "CancelButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!window.ShortcutEdited && !save.IsVisible && languageEvents == 2,
                "discard did not clear the shortcut draft after a language switch");

            minutes.Text = "10";
            otherLanguage.IsChecked = true;
            otherLanguage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.Close();
            Check(window.IsVisible && confirmation.Visibility == Visibility.Visible,
                "discard-and-close confirmation did not appear");
            discardAndClose.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!window.IsVisible && languageEvents == 4,
                "discard-and-close did not restore and close the draft");

            var shortcutWindow = new SettingsWindow(english, new Size(1366, 768));
            shortcutWindow.SetValues(3, "Ctrl+Alt+F10", english ? "en" : "zh-CN", true, true, true, 60, "light");
            shortcutWindow.Show();
            shortcutWindow.UpdateLayout();
            string page;
            Check(SettingsWindow.TryGetPageShortcut(Key.D2, Key.None, ModifierKeys.Alt, out page) && page == "playback",
                "Alt+2 did not open Playback with a direct number key");
            Check(SettingsWindow.TryGetPageShortcut(Key.System, Key.D4, ModifierKeys.Alt, out page) && page == "about",
                "Alt+4 did not open About through the system-key path");
            Check(!SettingsWindow.TryGetPageShortcut(Key.D4, Key.None, ModifierKeys.Control, out page) && page == null,
                "page shortcut was accepted without Alt");
            shortcutWindow.CloseFromBackend();
        }

        var narrow = new SettingsWindow(false, new Size(640, 360));
        narrow.Show();
        narrow.UpdateLayout();
        var reset = Field<Button>(narrow, "ResetHotkeyButton");
        Rect bounds = reset.TransformToAncestor(narrow).TransformBounds(new Rect(reset.RenderSize));
        Check(reset.IsVisible && bounds.Right <= narrow.ActualWidth + 1, "narrow window clips fixed-width controls");
        narrow.CloseFromBackend();

        File.WriteAllText(Path.Combine(output, "results.txt"),
            "Checks=" + checks + "; in-process WPF; fake data; no private desktop, hooks, APPLY, formal settings or display access." + Environment.NewLine);
    }

    private static T Field<T>(object target, string name) where T : class
    {
        return (T)target.GetType().GetField(name,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Public).GetValue(target);
    }
}
