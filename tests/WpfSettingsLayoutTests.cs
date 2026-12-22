using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenOffTray.SettingsTransport;
using ScreenOffTray.SettingsUi;
using ScreenOffTray.Shared;

internal static class WpfSettingsLayoutTests
{
    private static string output;
    private static int checks,exitCode;
    private const BindingFlags Fields=BindingFlags.Instance|BindingFlags.NonPublic;
    private static T Field<T>(object owner,string name)
    {
        return (T)owner.GetType().GetField(name,Fields).GetValue(owner);
    }
    private static void Check(bool value,string name)
    {
        if(!value)throw new Exception(name);
        checks++;File.AppendAllText(Path.Combine(output,"results.txt"),"PASS "+name+Environment.NewLine);
    }
    [STAThread] private static int Main(string[] args)
    {
        if(args.Length!=4)return 2;
        output=args[0];Directory.CreateDirectory(output);
        try {
            var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
            app.Startup+=Run;app.Run();return exitCode;
        }catch(Exception ex){File.WriteAllText(Path.Combine(output,"failure.txt"),ex.ToString());return 1;}
    }
    private static async void Run(object sender,StartupEventArgs args)
    {
        SettingsWindow window=null;
        try {
            foreach(bool english in new[]{false,true}) {
                window=new SettingsWindow(english,new Size(1366,768));
                const string unlistedPlayer = @"C:\IsolatedFixture\playing-outside-list.exe";
                string[] paths=Enumerable.Range(0,10).Select(i=>@"C:\IsolatedFixture\app"+i+".exe").ToArray();
                window.SetValues(3,"Ctrl+Alt+F10",english?"en":"zh-CN",true,true,true,87,"system");
                window.SetList(paths);
                window.SetSources(new[]{new PlayingSource{Path=unlistedPlayer,Name="Fixture player"}},true);
                window.SetStatus(english?"✓ Display ready":"✓ 显示已就绪","",false);
                window.Show();
                await window.Dispatcher.InvokeAsync(delegate{},DispatcherPriority.ApplicationIdle);

                string tag=english?"en":"zh";
                Check(Field<TextBlock>(window,"UpdatesDescription").TextWrapping==TextWrapping.Wrap,
                    tag+" allows the automatic update description to wrap");
                var minutes=Field<TextBox>(window,"MinutesInput");
                Field<Button>(window,"ResetHotkeyButton").Focus();
                var minutesClick=new MouseButtonEventArgs(Mouse.PrimaryDevice,0,MouseButton.Left){RoutedEvent=UIElement.PreviewMouseLeftButtonDownEvent};
                minutes.RaiseEvent(minutesClick);
                Check(minutesClick.Handled && minutes.IsKeyboardFocused && minutes.SelectionLength==minutes.Text.Length,
                    tag+" clicking idle minutes focuses and selects the current value");
                Check(!InputMethod.GetIsInputMethodEnabled(minutes),tag+" idle minutes receives digit input directly");
                var hit=VisualTreeHelper.HitTest(minutes,new Point(minutes.ActualWidth/2,minutes.ActualHeight/2));
                Check(hit!=null && (hit.VisualHit==minutes || minutes.IsAncestorOf(hit.VisualHit)),tag+" idle minutes center is hit testable");
                foreach(Key key in new[]{Key.D1,Key.NumPad1}) {
                    var keyEvent=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(minutes),0,key){RoutedEvent=Keyboard.PreviewKeyDownEvent};
                    minutes.RaiseEvent(keyEvent);
                    Check(!keyEvent.Handled,tag+" idle minutes does not block "+key+" key input");
                }
                minutes.SelectAll();
                TextCompositionManager.StartComposition(new TextComposition(InputManager.Current,minutes,"12"));
                Check(minutes.Text=="12" && window.Minutes==12,tag+" idle minutes accepts digit text input");
                minutes.Clear();
                TextCompositionManager.StartComposition(new TextComposition(InputManager.Current,minutes,"9"));
                Check(minutes.Text=="9" && window.Minutes==9,tag+" idle minutes accepts input after clearing");
                TextCompositionManager.StartComposition(new TextComposition(InputManager.Current,minutes,"x"));
                Check(minutes.Text=="9",tag+" idle minutes rejects nonnumeric typed text");
                minutes.Text="9999";Check(window.Minutes==1440,tag+" idle minutes clamps high draft values");
                minutes.Text="0";Check(window.Minutes==1,tag+" idle minutes clamps low draft values");
                minutes.Text="";Check(window.Minutes==3,tag+" idle minutes uses existing empty draft fallback");
                minutes.Text="invalid";Check(window.Minutes==3,tag+" idle minutes uses existing invalid draft fallback");
                minutes.Text="9999";
                var enter=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(minutes),0,Key.Enter){RoutedEvent=Keyboard.PreviewKeyDownEvent};
                minutes.RaiseEvent(enter);
                Check(enter.Handled && minutes.Text=="1440" && window.Minutes==1440,tag+" normalizes idle minutes on Enter");
                minutes.Text="";
                minutes.Focus();
                Field<Button>(window,"Preset10Button").Focus();
                Check(minutes.Text=="3" && window.Minutes==3,tag+" restores a visible fallback when idle minutes loses focus");
                minutes.Text="22";
                Field<Button>(window,"SaveButton").Focus();
                Check(minutes.Text=="22" && window.Minutes==22,tag+" idle minutes preserves the draft on focus loss");
                int saved=0;window.SaveRequested+=delegate{saved=window.Minutes;};
                Field<Button>(window,"SaveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(saved==22,tag+" save reads the existing minutes contract");
                var stepGrid=(Grid)minutes.Parent;
                var down=(Button)stepGrid.Children[0];var up=(Button)stepGrid.Children[2];
                down.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(window.Minutes==21,tag+" idle minutes minus remains functional");
                up.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(window.Minutes==22,tag+" idle minutes plus remains functional");
                minutes.Text="3";

                Check(window.Width==728 && window.Height==518 && window.ResizeMode==ResizeMode.CanResize,
                    tag+" uses the compact, resizable candidate window");
                Check(window.ActualWidth>0 && window.ActualHeight>0,tag+" has a visible native work area");
                Check(Field<Border>(window,"Shell").Margin==new Thickness(0),tag+" uses the glass shell as the window boundary without a display backdrop");
                Check(!window.AllowsTransparency,tag+" uses a compositor-compatible HWND rather than a layered transparent window");
                Check(NativeBackdrop.UsesNativeCorners || RegionWidth(new WindowInteropHelper(window).Handle)>0,
                    tag+" prefers native DWM corners with a clipped-region fallback");
                Check(Field<StackPanel>(window,"WhitelistRows").Children.Count==10,tag+" renders all ten allowlist entries");
                Check(!Field<Border>(window,"FooterBar").IsVisible,tag+" hides the footer with no draft changes");
                var hotkey=Field<TextBox>(window,"HotkeyInput");
                hotkey.ApplyTemplate();
                Check(hotkey.ActualHeight==30 && EntireTextLineFits(hotkey),tag+" displays the entire shortcut at the PR field height");
                Field<Button>(window,"ResetHotkeyButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(window.Shortcut=="Ctrl+Alt+F10" && window.ShortcutEdited && Field<Button>(window,"SaveButton").IsEnabled,
                    tag+" allows explicitly retrying registration of the same shortcut without another edit");
                int shortcutLanguageEvents=0;
                window.LanguageRequested+=delegate{shortcutLanguageEvents++;};
                var shortcutLanguage=Field<RadioButton>(window,english?"ChineseChoice":"EnglishChoice");
                shortcutLanguage.IsChecked=true;
                shortcutLanguage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(window.ShortcutEdited && Field<Button>(window,"SaveButton").IsEnabled && shortcutLanguageEvents==1,
                    tag+" language switch preserves a pending shortcut registration");
                Field<Button>(window,"CancelButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(!window.ShortcutEdited && !Field<Button>(window,"SaveButton").IsVisible && shortcutLanguageEvents==2,
                    tag+" discard clears the shortcut retry draft and restores the language");
                var recheck=Field<Button>(window,"TopRecheckButton");
                var sidebarCheck=Field<Button>(window,"SidebarStatusButton");
                int rechecks=0, preparations=0;
                window.RecheckRequested+=delegate{rechecks++;};window.PrepareRequested+=delegate{preparations++;};
                Check(!recheck.IsEnabled && !sidebarCheck.IsEnabled,tag+" disables both checks before the first setup state");
                recheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));sidebarCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var sidebarStatus=Field<TextBlock>(window,"SidebarStatusText");
                Check(rechecks==0 && sidebarStatus.IsEnabled && sidebarStatus.IsVisible,
                    tag+" blocks initial requests and keeps sidebar status readable");
                var setupNotice=Field<Border>(window,"SetupNotice");
                var badge=Field<Border>(window,"TopStatusBadge");
                var badgeText=Field<TextBlock>(window,"TopStatusBadgeText");
                window.ShowSetup(true,false,false,false,"","",false,true);
                string readyTitle = english?"Display ready":"显示已就绪";
                Check(sidebarStatus.Text==(english?"Ready":"屏幕已就绪") && (string)sidebarStatus.ToolTip==readyTitle &&
                      Field<TextBlock>(window,"TopStatusTitle").Text==readyTitle,
                    tag+" uses a short sidebar label and preserves the full ready title");
                Check(Field<TextBlock>(window,"TopStatusSub").Text==
                      (english?"Display matched · Window position restoration enabled":"显示器已匹配 · 已启用窗口位置恢复"),
                    tag+" restores the PR verified-display copy");
                Field<Button>(window,"Preset10Button").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(badge.IsVisible && badgeText.Text==(english?"After saving · 10 min":"保存后 · 10 分钟") &&
                      (string)badge.ToolTip==(english?"Auto off · 3 min":"3 分钟自动关屏"),
                    tag+" shows the pending interval and keeps the applied interval in its tooltip");
                window.SetEffectiveMinutes(8);
                Check(window.Minutes==10 && (string)badge.ToolTip==(english?"Auto off · 8 min":"8 分钟自动关屏"),
                    tag+" preserves the minute draft when the applied interval changes");
                window.SetEffectiveMinutes(3);
                Check(Field<Button>(window,"SaveButton").IsEnabled,tag+" exposes save only when edited");
                Field<Button>(window,"CancelButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(window.Minutes==3 && badgeText.Text==(english?"Auto off · 3 min":"3 分钟自动关屏"),
                    tag+" restores the applied interval on discard");
                var hotkeyEscape=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(hotkey),0,Key.Escape){RoutedEvent=Keyboard.PreviewKeyDownEvent};
                hotkey.Focus();
                window.UpdateLayout();
                Check(hotkey.IsKeyboardFocused && EntireTextLineFits(hotkey),tag+" focused shortcut keeps the full text line visible");
                hotkey.RaiseEvent(hotkeyEscape);
                Check(hotkeyEscape.Handled && !hotkey.IsKeyboardFocusWithin && window.IsVisible,
                    tag+" Escape exits shortcut capture without closing the window");
                window.SetStatus(english?"Display ready":"显示已就绪",english?"Auto off paused":"自动关屏已暂停",true);
                Check(!badge.IsVisible && Field<TextBlock>(window,"TopStatusSub").Text==(english?"Auto off paused":"自动关屏已暂停"),
                    tag+" prioritizes the actual pause reason over the auto-off interval");
                string reached=english?"Playback protection limit reached":"播放保护已到上限";
                window.SetPlaybackState(true,false);
                window.SetStatus(english?"Display ready":"显示已就绪",reached,false);
                Check(badge.IsVisible && badgeText.Text==(english?"Auto off · 3 min":"3 分钟自动关屏") && Field<TextBlock>(window,"TopStatusSub").Text==reached,
                    tag+" shows the active interval and the playback limit notice at the same time");
                window.SetPlaybackState(false,false);
                window.SetStatus(english?"Display ready":"显示已就绪",english
                    ? "Example Media Production and Streaming Application Studio is playing · automatic screen-off is paused"
                    : "播放保护测试播放器 - 正在播放一段用于核对状态说明换行的长视频，自动关屏已暂停",true);
                window.UpdateLayout();
                var statusStrip=Field<Border>(window,"ReadyStatusStrip");
                var description=Field<TextBlock>(window,"TopStatusSub");
                Rect descriptionBounds=description.TransformToAncestor(statusStrip).TransformBounds(new Rect(description.RenderSize));
                Rect checkBounds=recheck.TransformToAncestor(statusStrip).TransformBounds(new Rect(recheck.RenderSize));
                Check(descriptionBounds.Right<=checkBounds.Left && description.ActualHeight>=description.FontSize*2,
                    tag+" wraps a long pause reason without placing any text beneath the check button");
                var badgeTitle=Field<TextBlock>(window,"TopStatusTitle");
                Check(statusStrip.Padding==new Thickness(14,11,14,11) && badge.Margin==new Thickness(8,0,0,0) &&
                      badgeTitle.FontSize==13.5 && Field<TextBlock>(window,"TopStatusSub").FontSize==12,
                    tag+" preserves the PR status card hierarchy and spacing");
                string checkingTitle = english?"Checking displays…":"正在核验显示…";
                window.SetStatus(checkingTitle,"",false);
                window.ShowSetup(false,false,false,false,"Checking display conditions","previous preparation succeeded",true);
                Check(sidebarStatus.Text==(english?"Checking":"核验中") && (string)sidebarStatus.ToolTip==checkingTitle &&
                      badgeTitle.Text==checkingTitle,tag+" shortens only the sidebar while settling");
                Check(setupNotice.Visibility==Visibility.Collapsed && !Field<Button>(window,"NoticeAction").IsEnabled &&
                    !badge.IsVisible && !Field<TextBlock>(window,"TopStatusSub").IsVisible,
                    tag+" avoids showing verified or automatic-off copy while the layout is settling");
                window.ShowSetup(false,true,false,false,"Display-scale notifications are unavailable","Scale notification error");
                Check(setupNotice.Visibility==Visibility.Visible && Field<TextBlock>(window,"NoticeBody").Text.Contains("unavailable"),
                    tag+" keeps known faults visible during a read-only check");
                window.ShowSetup(false,false,true,false,"Preparing displays","",false);
                Check(sidebarStatus.Text==(english?"Preparing":"准备中"),tag+" keeps preparation distinct from checking");
                string notReadyTitle = english?"Display layout changed":"显示布局已变化";
                window.SetStatus(notReadyTitle,"",false);
                window.ShowSetup(false,false,false,false,"The trusted layout differs","mismatch");
                Check(sidebarStatus.Text==(english?"Not ready":"未就绪") && (string)sidebarStatus.ToolTip==notReadyTitle &&
                      badgeTitle.Text==notReadyTitle,tag+" keeps an actionable mismatch distinct from readiness");
                Check(setupNotice.Visibility==Visibility.Visible && Field<TextBlock>(window,"NoticeIcon").Text=="!",
                    tag+" still shows attention for a completed mismatching check");
                window.ShowSetup(false,false,false,false,"The virtual endpoint is unavailable","unavailable",false,true);
                Check(sidebarCheck.IsEnabled && !Field<Button>(window,"NoticeAction").IsEnabled,
                    tag+" keeps read-only recheck independent from the preparation gate");
                window.ShowSetup(true,false,false,false,"Ready","");
                Check(!recheck.IsEnabled && !sidebarCheck.IsEnabled,tag+" respects a missing recheck permission even when ready");
                foreach(int state in new[]{0,1,2}) {
                    window.ShowSetup(true,state==0,state==1,false,"Working","",state==2,true);
                    recheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));sidebarCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(!recheck.IsEnabled && !sidebarCheck.IsEnabled && rechecks==0,
                        tag+" blocks both checks during "+new[]{"checking","preparing","settling"}[state]);
                }
                window.ShowSetup(true,false,false,false,"Ready","",false,true);
                window.SetBusy(true);
                Check(!recheck.IsEnabled && !sidebarCheck.IsEnabled,tag+" disables both checks when the view is busy");
                window.SetBusy(false);
                recheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                sidebarCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(recheck.IsEnabled && sidebarCheck.IsEnabled && rechecks==2 && preparations==0,tag+" both checks raise the same event without starting preparation");
                var noticeAction=Field<Button>(window,"NoticeAction");
                window.ShowSetup(false,false,false,true,"Missing 2880 × 1800","strict check",false,true);
                Check(noticeAction.IsVisible && noticeAction.IsEnabled && (string)noticeAction.Content==(english?"Fix now":"一键修复"),
                    tag+" exposes the localized repair action for an exact missing mode");
                noticeAction.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(preparations==1 && rechecks==2,tag+" only the repair action emits the preparation command");
                window.ShowSetup(false,false,false,false,"Other output","",false,true);
                noticeAction.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(noticeAction.Visibility==Visibility.Collapsed && preparations==1 && recheck.IsEnabled && sidebarCheck.IsEnabled,
                    tag+" hides the repair action for another output without disabling read-only checks");
                int migration=0;
                window.MigrationRequested+=value=>migration=value;
                window.SetMigrationChoices(new[]{3,8});
                window.ShowSetup(false,false,false,false,"The trusted layout differs","mismatch",false,true);
                var choices=Field<ComboBox>(window,"MigrationChoices");
                var applyMigration=Field<Button>(window,"MigrationApply");
                Check(choices.IsVisible && choices.IsEnabled && !applyMigration.IsEnabled && !minutes.IsEnabled,
                    tag+" leaves the migration selector available and ordinary settings gated until selection");
                Check(setupNotice.IsVisible && Field<TextBlock>(window,"NoticeBody").Text.Contains("trusted layout") &&
                      Field<Border>(window,"MigrationPanel").IsVisible,
                    tag+" keeps the display fault visible while migration is pending");
                window.ShowSetup(true,false,false,false,"Ready","",false,true);
                Check(Field<TextBlock>(window,"NoticeBody").Text==
                      (english?"Previous timeouts differ. Choose the value to keep.":"发现不同的旧关闭时间，请选择要保留的值。"),
                    tag+" explains migration when the display itself is ready");
                window.ShowSetup(false,false,false,false,"The trusted layout differs","mismatch",false,true);
                choices.SelectedItem=8;
                Check(applyMigration.IsEnabled,tag+" makes Apply available after choosing previous settings");
                applyMigration.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(migration==8,tag+" sends the selected previous timeout");
                window.SetMigrationChoices(new int[0]);
                Check(minutes.IsEnabled,tag+" re-enables ordinary settings after migration");
                Check(Field<StackPanel>(window,"PlayingRows").Children.Count>0,tag+" renders the isolated current playback row");
                var summary=Field<TextBlock>(window,"PlaybackSummary");
                var unlistedColumns=(Grid)((Border)Field<StackPanel>(window,"PlayingRows").Children[0]).Child;
                var addUnlisted=(Button)((StackPanel)unlistedColumns.Children[2]).Children[1];
                Check(summary.Text.Contains(english?"allowlist an app":"加入白名单后") && addUnlisted.IsEnabled &&
                      (string)addUnlisted.Content==(english?"Add":"加入"),
                    tag+" exposes Add and describes an unlisted app consistently");
                window.SetSources(new[]{new PlayingSource{Path=paths[0],Name="Fixture player",Whitelisted=true,Protected=true}},true);
                Check(summary.Text.Contains(english?"paused":"已暂缓"),tag+" reports a backend-confirmed protected app");
                window.SetSources(new[]{new PlayingSource{Path=paths[0],Name="Fixture player",Whitelisted=true,Protected=true,PlaybackUnconfirmed=true}},true);
                var playbackColumns=(Grid)((Border)Field<StackPanel>(window,"PlayingRows").Children[0]).Child;
                var playbackText=(StackPanel)playbackColumns.Children[1];
                Check(summary.Text.Contains(english?"unconfirmed":"发声状态待确认") && summary.Text.Contains(english?"paused":"已暂缓") &&
                      ((TextBlock)playbackText.Children[1]).Text.Contains(english?"unconfirmed":"发声状态待确认"),
                      tag+" refreshes unconfirmed playback in the row and protected summary");
                window.SetSources(new[]{new PlayingSource{Path=paths[0],Name="Fixture player",Whitelisted=true,Protected=false}},true);
                window.SetPlaybackState(false,true);
                Check(summary.Text.Contains(english?"manually paused":"手动暂停"),tag+" distinguishes manual pause from an unlisted app");
                window.SetSources(new[]{
                    new PlayingSource{Path=paths[0],Name="Fixture allowlisted app",Whitelisted=true,PlaybackUnconfirmed=true},
                    new PlayingSource{Path=unlistedPlayer,Name="Fixture playing app"}
                },true);
                Check(summary.Text==(english?"Auto off is manually paused":"自动关屏已被手动暂停"),
                    tag+" manual pause does not attribute confirmed playback to an unconfirmed allowlisted app");
                window.SetPlaybackState(true,false);
                Check(summary.Text.Contains(english?"timeout reached":"已到超时兜底上限"),tag+" reports that the playback limit ended protection");

                ShowPage(window,"playback");
                var whitelistScroll=(ScrollViewer)Field<StackPanel>(window,"WhitelistRows").Parent;
                Check(whitelistScroll.MaxHeight==164 && whitelistScroll.VerticalScrollBarVisibility==ScrollBarVisibility.Auto,
                    tag+" keeps the PR inner allowlist scroll area");
                var limitInput=Field<TextBox>(window,"ProtectionMinutesInput");
                limitInput.Text="0";
                limitInput.Focus();
                Field<CheckBox>(window,"ProtectionLimitSwitch").Focus();
                Check(limitInput.Text=="1" && window.ProtectionMinutes==1,
                    tag+" normalizes the safety timeout to its visible applied value");
                var search=Field<TextBox>(window,"WhitelistSearchInput");
                search.Text="app6.exe";
                search.Focus();
                window.UpdateLayout();
                Check(search.IsKeyboardFocused && search.ActualHeight==28 && EntireTextLineFits(search),
                    tag+" focused allowlist search displays the entire typed line at the PR field height");
                var list=Field<StackPanel>(window,"WhitelistRows");
                Check(list.Children.Count==1,tag+" filters the allowlist by path");
                var row=(Grid)((Border)list.Children[0]).Child;
                var remove=(Button)row.Children[2];
                string removed=null;
                window.RemovePathRequested+=path=>removed=path;
                window.SetListBusy(true);
                remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(!remove.IsEnabled && removed==null && !Field<Button>(window,"CloseButton").IsEnabled &&
                      Field<TextBlock>(window,"PlaybackSummary").Text==(english?"Saving allowlist…":"正在保存白名单…"),
                    tag+" shows allowlist progress and blocks duplicate actions and window close");
                window.SetListBusy(false);
                remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(removed==paths[6] && Field<Button>(window,"CloseButton").IsEnabled,
                    tag+" re-enables row actions and close after the list write");
                search.Text="no match";
                Check(list.Children.Count==0 && Field<Border>(window,"WhitelistEmptyPanel").IsVisible,
                    tag+" shows a distinct no-match state");
                search.Clear();
                window.SetSources(null,false);
                ShowPage(window,"appearance");
                int languageEvents=0;
                window.LanguageRequested+=delegate{languageEvents++;};
                var otherLanguage=Field<RadioButton>(window,english?"ChineseChoice":"EnglishChoice");
                otherLanguage.IsChecked=true;
                otherLanguage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(window.UiLanguage==(english?"zh-CN":"en") && languageEvents==1 &&
                      Field<TextBlock>(window,"PageTitle").Text==(english?"外观":"Appearance"),
                      tag+" switches the current page and resources immediately");
                Check(Field<Border>(window,"PlaybackEmptyPanel").Visibility==Visibility.Collapsed &&
                      Field<TextBlock>(window,"PlaybackSummary").Text.Contains(english?"暂无法读取":"unavailable"),
                      tag+" keeps unavailable audio distinct from no playback after changing language");
                Field<Button>(window,"CancelButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(window.UiLanguage==(english?"en":"zh-CN") && languageEvents==2 &&
                      Field<TextBlock>(window,"PageTitle").Text==(english?"Appearance":"外观"),
                      tag+" discard restores the language and notifies the pipe presenter");
                window.SetPlaybackState(false,false);
                window.SetSources(new[]{new PlayingSource{Path=unlistedPlayer,Name="Fixture player"}},true);

                string lightShell=null,darkShell=null,systemShell=null;
                foreach(string theme in new[]{"system","light","dark","light-solid","dark-solid","system-solid"}) {
                    window.SetValues(3,"Ctrl+Alt+F10",english?"en":"zh-CN",true,true,true,87,theme);
                    Check(window.InterfaceTheme==theme,tag+" applies "+theme+" appearance");
                    var shellBrush=Field<Border>(window,"Shell").Background;
                    bool solid=ThemeMode.GetMaterial(theme)==ThemeMode.MaterialSolid;
                    var fill=((SolidColorBrush)window.FindResource("FillControl"));
                    Check(solid ? !window.UsesDesktopBackdrop && shellBrush is SolidColorBrush && fill.Color.A==255
                                : shellBrush is LinearGradientBrush && ((LinearGradientBrush)shellBrush).GradientStops.All(s=>window.UsesDesktopBackdrop?s.Color.A<255:s.Color.A==255),
                        tag+" uses native material or an explicit opaque fallback for "+theme);
                    if(!solid) {
                        string shellColor=((LinearGradientBrush)shellBrush).GradientStops[0].Color.ToString();
                        if(theme=="light")lightShell=shellColor;
                        else if(theme=="dark")darkShell=shellColor;
                        else systemShell=shellColor;
                        Check(((LinearGradientBrush)Field<Border>(window,"Shell").BorderBrush).GradientStops.Count==4,
                              tag+" retains the four-stop glass edge for "+theme);
                    }
                    var listTitle=FirstRowTitle(list);
                    var playbackTitle=FirstRowTitle(Field<StackPanel>(window,"PlayingRows"));
                    Check(listTitle.Foreground==window.FindResource("Text1") && playbackTitle.Foreground==window.FindResource("Text1"),
                        tag+" existing playback and allowlist text follows "+theme);
                    ShowPage(window,"appearance");
                    Capture(window,"appearance-"+theme+"-"+tag+".png");
                }
                Check(lightShell!=darkShell,tag+" uses distinct light and dark top-level colors");
                Check(systemShell==lightShell || systemShell==darkShell,tag+" resolves system appearance to light or dark");
                var hwnd=new WindowInteropHelper(window).Handle;
                IntPtr marker=CreateRectRgn(0,0,9,9);
                if(SetWindowRgn(hwnd,marker,false)==0){DeleteObject(marker);throw new Exception("Test region attachment failed");}
                object[] dpiMessage={hwnd,0x2E0,IntPtr.Zero,IntPtr.Zero,false};
                window.GetType().GetMethod("OnBackdropMessage",Fields).Invoke(window,dpiMessage);
                Check(RegionWidth(hwnd)==9,tag+" defers DPI clipping until WPF has processed the native message");
                await window.Dispatcher.InvokeAsync(delegate{},DispatcherPriority.ApplicationIdle);
                int cornerPreference;
                int cornerResult=DwmGetWindowAttribute(hwnd,33,out cornerPreference,4);
                if(NativeBackdrop.UsesNativeCorners)
                    Check(cornerResult>=0 && cornerPreference==2 && !TryGetRegionWidth(hwnd) &&
                          Field<Border>(window,"Shell").CornerRadius.TopLeft==0,
                        tag+" keeps native DWM corners and removes the temporary GDI region after the DPI handler completes");
                else
                    Check(RegionWidth(hwnd)>9,tag+" rebuilds the rounded fallback region after the DPI handler completes");
                Check(!NativeBackdrop.Apply(hwnd,false,false,true),tag+" disables native material for the high-contrast path without changing system settings");
                var palette=new ResourceDictionary();
                ThemePalette.Apply(palette,false,false,false,true);
                Check(palette["AccentSoft"]==SystemColors.HighlightBrush && palette["AccentSoftForeground"]==SystemColors.HighlightTextBrush,
                    tag+" pairs system highlight and foreground for high-contrast presets");
                int nativeMode;int result=DwmGetWindowAttribute(hwnd,38,out nativeMode,4);
                Check(result<0 || nativeMode==1,tag+" requests no system backdrop on the accessible fallback path");
                window.SetValues(3,"Ctrl+Alt+F10",english?"en":"zh-CN",true,true,true,87,"light");
                result=DwmGetWindowAttribute(hwnd,38,out nativeMode,4);
                Check(!window.UsesDesktopBackdrop || (result>=0 && nativeMode==3),tag+" attaches Desktop Acrylic when supported; actual blur requires desktop photographs");
                Check(((SolidColorBrush)Field<Border>(window,"FooterBar").Background).Color.A==(window.UsesDesktopBackdrop?0xE6:0xFF),
                    tag+" keeps the footer on the glass material with an opaque unsupported fallback");
                Check(window.FindName("WarmChoice")==null && window.FindName("BlackChoice")==null,tag+" removes the reference test background from product theme choices");
                Check(Field<RadioButton>(window,"SystemChoice").Content.ToString()==(english?"System":"跟随系统") && Field<RadioButton>(window,"LightChoice").Content.ToString()==(english?"Light":"浅色") && Field<RadioButton>(window,"DarkChoice").Content.ToString()==(english?"Dark":"深色"),tag+" preserves the three color choices");
                window.SetValues(3,"Ctrl+Alt+F10",english?"en":"zh-CN",true,true,true,87,"geometry");Check(window.InterfaceTheme=="light",tag+" migrates legacy geometry theme to light");
                window.SetValues(3,"Ctrl+Alt+F10",english?"en":"zh-CN",true,true,true,87,"warm");Check(window.InterfaceTheme=="light",tag+" migrates removed warm test background to light");
                window.SetValues(3,"Ctrl+Alt+F10",english?"en":"zh-CN",true,true,true,87,"black");Check(window.InterfaceTheme=="dark",tag+" migrates legacy black theme to dark");
                var updateButton=Field<Button>(window,"UpdateButton");
                window.SetValues(3,"Ctrl+Alt+F10",english?"en":"zh-CN",true,true,true,87,"light");
                ShowPage(window,"about");
                window.SetUpdate("",false);
                var updateStatus=Field<TextBlock>(window,"UpdateStatusText");
                Check(!updateStatus.IsVisible,tag+" hides the update status until there is a result");
                var latest=english?"You’re up to date.":"已是最新版本。";
                window.SetUpdate(latest,false);
                Check(updateStatus.IsVisible && updateStatus.Text==latest,tag+" shows the confirmed check result");
                window.SetUpdate("ignored",false,"",0,true,true);
                Check(updateStatus.Text==(english?"Up to date":"已是最新") && Field<System.Windows.Shapes.Ellipse>(window,"UpdateLatestDot").IsVisible && Object.ReferenceEquals(updateStatus.Foreground,window.FindResource("Success")),tag+" shows the green latest indicator");
                window.ApplyLanguage(!english);
                Check(updateStatus.Text==(english?"已是最新":"Up to date"),tag+" localizes the latest status when language changes");
                window.ApplyLanguage(english);
                window.SetUpdate("found",true);
                Check(!Field<System.Windows.Shapes.Ellipse>(window,"UpdateLatestDot").IsVisible && Object.ReferenceEquals(updateStatus.Foreground,window.FindResource("Accent")),tag+" restores the ordinary update status");
                var history=Field<Button>(window,"ReleaseHistoryButton");
                window.SetValues(3,"Ctrl+Alt+F10",english?"en":"zh-CN",true,true,true,87,"dark-solid");
                Check(Object.ReferenceEquals(history.Foreground,window.FindResource("Accent")),tag+" changelog link follows the app's dark accent");
                window.SetValues(3,"Ctrl+Alt+F10",english?"en":"zh-CN",true,true,true,87,"light");
                var updateCard=Field<Border>(window,"UpdateCard");
                var historyCard=Field<Border>(window,"ReleaseHistoryCard");
                var releaseList=Field<StackPanel>(window,"ReleaseVersions");
                var pageScroll=Field<ScrollViewer>(window,"PageScroll");
                window.UpdateLayout();
                Check(historyCard.Visibility==Visibility.Collapsed && releaseList.Children.Count==0,tag+" history card starts hidden and loads lazily");
                var cardPosition=updateCard.TranslatePoint(new Point(0,0),pageScroll);
                var buttonPosition=updateButton.TranslatePoint(new Point(0,0),updateCard);
                var historyPosition=history.TranslatePoint(new Point(0,0),updateCard);
                double cardWidth=updateCard.ActualWidth,cardHeight=updateCard.ActualHeight,buttonWidth=updateButton.ActualWidth,viewportWidth=pageScroll.ViewportWidth;
                history.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                Check(historyCard.IsVisible && historyCard.CornerRadius.TopLeft>0 &&
                    updateCard.TranslatePoint(new Point(0,0),pageScroll)==cardPosition &&
                    updateCard.ActualWidth==cardWidth && updateCard.ActualHeight==cardHeight &&
                    updateButton.TranslatePoint(new Point(0,0),updateCard)==buttonPosition && updateButton.ActualWidth==buttonWidth &&
                    history.TranslatePoint(new Point(0,0),updateCard)==historyPosition && pageScroll.ViewportWidth==viewportWidth,
                    tag+" opening a separate rounded history card keeps update card and buttons fixed");
                Check(releaseList.Children.Count==26,tag+" history contains all 26 releases");
                var firstRelease=(Expander)releaseList.Children[0];
                var previousRelease=(Expander)releaseList.Children[1];
                var firstHeader=(StackPanel)firstRelease.Header;
                var previousHeader=(StackPanel)previousRelease.Header;
                Check(firstRelease.IsExpanded && !previousRelease.IsExpanded &&
                    ((TextBlock)firstHeader.Children[0]).Text=="0.3.6" &&
                    ((TextBlock)firstHeader.Children[1]).Text==(english?"2026-12-22 · Improved 3 · Fixed 2":"2026-12-22 · 改进 3 项 · 修复 2 项"),
                    tag+" history opens on the published 0.3.6 with its date and section counts");
                Check(((TextBlock)previousHeader.Children[0]).Text=="0.3.5" &&
                    ((TextBlock)previousHeader.Children[1]).Text==(english?"2026-12-09 · Added 2 · Fixed 2":"2026-12-09 · 新增 2 项 · 修复 2 项"),
                    tag+" history preserves the published 0.3.5 date and section counts");
                previousRelease.IsExpanded=true;
                Check(previousRelease.IsExpanded && ((StackPanel)previousRelease.Content).Children.Count>0,tag+" published release expands to an offline changelog");
                history.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                Check(historyCard.Visibility==Visibility.Collapsed && updateCard.ActualWidth==cardWidth && updateCard.ActualHeight==cardHeight &&
                    updateButton.TranslatePoint(new Point(0,0),updateCard)==buttonPosition && pageScroll.ViewportWidth==viewportWidth,
                    tag+" closing the whole history card keeps update card and button fixed");
                history.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(previousRelease.IsExpanded && releaseList.IsVisible,tag+" retains expanded releases after closing and reopening history");
                window.ApplyLanguage(!english);
                Check(((Expander)releaseList.Children[1]).IsExpanded,tag+" retains expanded releases after changing language");
                window.ApplyLanguage(english);
                history.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(updateButton.Content.ToString()==(english?"Download update":"下载更新") &&
                    Field<Button>(window,"ManualUpdateButton").IsVisible,tag+" offers in-app and manual download for a verifiable installer");
                string downloadText = english?"Downloading installer… 42%":"正在下载安装包… 42%";
                window.SetUpdate(downloadText,true,"downloading",42);
                window.UpdateLayout();
                Check(!updateButton.IsEnabled && updateStatus.Text==downloadText && Field<ProgressBar>(window,"UpdateProgress").Value==42 &&
                      Field<ProgressBar>(window,"UpdateProgress").IsVisible && Field<Button>(window,"CancelUpdateButton").IsVisible &&
                      updateStatus.TranslatePoint(new Point(updateStatus.ActualWidth,0),updateCard).X<=history.TranslatePoint(new Point(0,0),updateCard).X &&
                      history.TranslatePoint(new Point(history.ActualWidth,0),updateCard).X<=updateButton.TranslatePoint(new Point(0,0),updateCard).X,
                    tag+" download keeps progress and status left of the update actions");
                window.SetUpdate("verified",true,"ready",100);Check(updateButton.IsEnabled && updateButton.Content.ToString()==(english?"Save and restart to update":"保存并重启更新") && !Field<ProgressBar>(window,"UpdateProgress").IsVisible,tag+" verified package requires explicit save and restart");
                Capture(window,"settings-update-ready-"+tag+".png");
                double previousWidth = window.Width;
                window.Width = 660;
                window.SetUpdate(english?"Installer verified. Save your settings and restart the application to update.":"安装包已校验。请先保存设置，再重启软件并完成更新安装。",true,"ready",100);
                window.UpdateLayout();
                Check(updateStatus.ActualHeight>=updateStatus.FontSize*2 &&
                    updateStatus.TranslatePoint(new Point(updateStatus.ActualWidth,0),updateCard).X<=history.TranslatePoint(new Point(0,0),updateCard).X,
                    tag+" wraps long installation instructions before the action buttons at narrow width");
                window.Width=previousWidth;
                window.SetUpdate("failed",true,"failed");Check(updateButton.IsEnabled && Field<Button>(window,"ManualUpdateButton").IsVisible,tag+" failed download supports retry and manual recovery");
                window.SetUpdate("missing digest",true,"",0,false);Check(updateButton.Content.ToString()==(english?"Download manually":"手动下载"),tag+" unverifiable release never offers in-app installation");
                Check(Field<Button>(window,"ManualUpdateButton").IsVisible,tag+" unverifiable release exposes the manual action");
                window.SetUpdate("applying",true,"applying");Check(!updateButton.IsEnabled && !Field<Button>(window,"CancelUpdateButton").IsVisible,tag+" committed installation cannot be resubmitted");
                window.SetUpdate("",false);Check(updateButton.Content.ToString()==(english?"Check updates":"检查更新"),tag+" restores update check when no version is available");
                Check(window.FindName("GeometryLayer")==null,tag+" removes the reference image's colored geometry wallpaper");
                var swatch=Field<RadioButton>(window,"SwatchLightGlass");
                Check(swatch.GroupName=="AppearancePreset" && Double.IsNaN(swatch.Height) && swatch.Padding==new Thickness(8),
                    tag+" keeps the PR preset dimensions with radio-button semantics");
                ShowPage(window,"playback");Capture(window,"settings-playback-"+tag+".png");
                ShowPage(window,"about");Capture(window,"settings-about-"+tag+".png");
                window.SetValues(3,"Ctrl+Alt+F10",english?"en":"zh-CN",true,true,true,87,"light");
                window.SetUpdate(english?"Version 0.2.5 is available.":"发现新版本 v0.2.5",true);
                Capture(window,"settings-about-update-light-"+tag+".png");
                window.SetUpdate("",false);
                ShowPage(window,"general");
                Field<Button>(window,"Preset10Button").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var closeLayer=Field<Grid>(window,"CloseConfirmLayer");
                var closeButton=Field<Button>(window,"CloseButton");
                window.SetBusy(true);
                closeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.Close();
                Check(!closeButton.IsEnabled && window.IsVisible && !closeLayer.IsVisible && window.Minutes==10,
                    tag+" rejects closing during a save without offering discard or changing the draft");
                window.SetBusy(false);
                window.Close();
                Check(window.IsVisible && closeLayer.IsVisible && Field<Button>(window,"ContinueEditingButton").IsKeyboardFocused,
                    tag+" asks inside the window before discarding unsaved changes");
                var discard=Field<Button>(window,"DiscardAndCloseButton");
                discard.Focus();
                discard.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                Check(Field<Button>(window,"ContinueEditingButton").IsKeyboardFocused,tag+" cycles Tab inside the close confirmation");
                window.SetBusy(true);
                Check(!closeLayer.IsVisible && window.Minutes==10,tag+" dismisses an open discard prompt if saving starts");
                window.SetBusy(false);
                window.Close();
                Field<Button>(window,"ContinueEditingButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(!closeLayer.IsVisible && window.IsVisible,tag+" continue editing returns to the draft");
                Field<Button>(window,"CancelButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ShowPage(window,"general");Capture(window,"settings-general-"+tag+".png");
                if(!english) {
                    // Same ready state and solid surface as the HTML comparison.
                    window.SetValues(3,"Ctrl+Alt+F10","zh-CN",true,true,false,60,"light-solid");
                    window.SetStatus("屏幕已就绪","1 块显示器已匹配 · 已启用窗口位置恢复",false);
                    window.ShowSetup(true,false,false,false,"","",false,true);
                    Capture(window,"template-general.png");
                    ShowPage(window,"about");
                    Capture(window,"template-about.png");
                    ShowPage(window,"appearance");
                    Capture(window,"template-appearance.png");
                    const string edge=@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
                    window.SetList(new[]{@"C:\Program Files\NetEase\CloudMusic\cloudmusic.exe",
                        @"C:\Program Files\DAUM\PotPlayer\PotPlayerMini64.exe",edge,@"C:\Program Files\VideoLAN\VLC\vlc.exe"});
                    window.SetSources(new[]{new PlayingSource{Path=@"C:\Fixture\AppData\Roaming\Spotify\Spotify.exe",Name="Spotify"},
                        new PlayingSource{Path=edge,Name="Microsoft Edge",Whitelisted=true,Protected=true}},true);
                    window.SetPlaybackState(false,false);
                    ShowPage(window,"playback");
                    Capture(window,"template-playback.png");
                    window.SetStatus("屏幕已就绪","",false);
                    ShowPage(window,"general");
                }
                Field<Button>(window,"Preset10Button").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                int closeLanguageEvents=0;
                window.LanguageRequested+=delegate{closeLanguageEvents++;};
                var closeLanguage=Field<RadioButton>(window,english?"ChineseChoice":"EnglishChoice");
                closeLanguage.IsChecked=true;
                closeLanguage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.Close();
                Check(window.IsVisible && closeLayer.IsVisible,tag+" discard-and-close asks before losing the draft");
                Field<Button>(window,"DiscardAndCloseButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(!window.IsVisible && window.Minutes==3 && window.UiLanguage==(english?"en":"zh-CN") && closeLanguageEvents==2,
                    tag+" discard-and-close restores the applied draft and closes");
                window=null;
                string shortcutPage;
                Check(SettingsWindow.TryGetPageShortcut(Key.D1,Key.None,ModifierKeys.Alt,out shortcutPage) && shortcutPage=="general" &&
                      SettingsWindow.TryGetPageShortcut(Key.D2,Key.None,ModifierKeys.Alt,out shortcutPage) && shortcutPage=="playback" &&
                      SettingsWindow.TryGetPageShortcut(Key.System,Key.D3,ModifierKeys.Alt,out shortcutPage) && shortcutPage=="appearance" &&
                      SettingsWindow.TryGetPageShortcut(Key.System,Key.D4,ModifierKeys.Alt,out shortcutPage) && shortcutPage=="about",
                    tag+" resolves Alt+1 through Alt+4 for direct and system keys");
                Check(!SettingsWindow.TryGetPageShortcut(Key.D4,Key.None,ModifierKeys.Control,out shortcutPage) && shortcutPage==null,
                    tag+" rejects page shortcuts without Alt");
                continue;
            }
            window=new SettingsWindow(false,new Size(640,360));
            Check(window.Width<=608 && window.Height<=328,"small work area caps the window instead of enforcing a larger minimum");
            window.Show();
            await window.Dispatcher.InvokeAsync(delegate{},DispatcherPriority.ApplicationIdle);
            var reset=Field<Button>(window,"ResetHotkeyButton");
            var resetBounds=reset.TransformToAncestor(window).TransformBounds(new Rect(0,0,reset.ActualWidth,reset.ActualHeight));
            Check(reset.IsVisible && resetBounds.Left>=0 && resetBounds.Right<=window.ActualWidth+1,"compact sidebar keeps fixed-width controls reachable");
            Check(window.FindName("GeneralNavText").Equals(null)==false && ((TextBlock)window.FindName("GeneralNavText")).Visibility==Visibility.Collapsed,"compact sidebar keeps navigation tooltips with collapsed labels");
            ShowPage(window,"appearance");
            window.UpdateLayout();
            Check(Grid.GetRow(Field<RadioButton>(window,"SwatchLightSolid"))==2 && Field<RadioButton>(window,"SwatchDarkSolid").ActualWidth>80,
                "compact appearance uses the template's two-column preset layout");
            ShowPage(window,"general");
            window.ShowSetup(false,false,false,false,"The trusted layout differs","",false,true);
            window.UpdateLayout();
            var compactCheck=Field<Button>(window,"SidebarStatusButton");
            var capsule=Field<Border>(window,"SidebarStatusCapsule");
            var compactCheckBounds=compactCheck.TransformToAncestor(capsule).TransformBounds(new Rect(compactCheck.RenderSize));
            int compactRechecks=0;
            window.RecheckRequested+=delegate{compactRechecks++;};
            compactCheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Field<Border>(window,"SetupNotice").IsVisible && !Field<Button>(window,"TopRecheckButton").IsVisible &&
                  compactCheck.IsVisible && compactCheck.IsEnabled && compactRechecks==1 &&
                  VisualTreeHelper.HitTest(capsule, new Point(compactCheckBounds.X+compactCheckBounds.Width/2,compactCheckBounds.Y+compactCheckBounds.Height/2))!=null &&
                  new Rect(capsule.RenderSize).Contains(compactCheckBounds),"status notice still has a reachable read-only check in the compact sidebar");
            window.Close();window=null;
            File.WriteAllText(Path.Combine(output,"ready-ms.txt"),"0");
            File.AppendAllText(Path.Combine(output,"results.txt"),"Checks="+checks+"; private non-input desktop; fake data and callbacks; no hooks, APPLY, formal settings or display access."+Environment.NewLine);
        }catch(Exception ex) {
            exitCode=1;File.WriteAllText(Path.Combine(output,"failure.txt"),ex.ToString());
        }finally {
            if(window!=null)window.Close();
            Application.Current.Shutdown(exitCode);
        }
    }
    private static bool EntireTextLineFits(TextBox input)
    {
        var host=(ScrollViewer)input.Template.FindName("PART_ContentHost",input);
        return host.ExtentHeight>0 && host.ViewportHeight>=host.ExtentHeight-0.5;
    }
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window,int attribute,out int value,int size);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect {internal int Left,Top,Right,Bottom;}
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left,int top,int right,int bottom);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr region);
    [DllImport("gdi32.dll")] private static extern int GetRgnBox(IntPtr region,out NativeRect bounds);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr window,IntPtr region,bool redraw);
    [DllImport("user32.dll")] private static extern int GetWindowRgn(IntPtr window,IntPtr region);
    private static int RegionWidth(IntPtr window)
    {
        IntPtr region=CreateRectRgn(0,0,0,0);
        try {NativeRect rect;if(GetWindowRgn(window,region)==0 || GetRgnBox(region,out rect)==0)throw new Exception("Test window has no native region");return rect.Right-rect.Left;}
        finally {DeleteObject(region);}
    }
    private static bool TryGetRegionWidth(IntPtr window)
    {
        IntPtr region=CreateRectRgn(0,0,0,0);
        try {NativeRect rect;return GetWindowRgn(window,region)!=0 && GetRgnBox(region,out rect)!=0;}
        finally {DeleteObject(region);}
    }
    private static void ShowPage(SettingsWindow window,string page)
    {
        window.GetType().GetMethod("ShowPage",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(window,new object[]{page});
    }
    private static TextBlock FirstRowTitle(StackPanel rows)
    {
        var columns=(Grid)((Border)rows.Children[0]).Child;
        return (TextBlock)((StackPanel)columns.Children[1]).Children[0];
    }
    private static void Capture(Window window,string name)
    {
        window.UpdateLayout();
        var content=(FrameworkElement)window.Content;
        var bitmap=new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth),(int)Math.Ceiling(content.ActualHeight),96,96,PixelFormats.Pbgra32);
        bitmap.Render(content);
        var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));
        using(var stream=File.Create(Path.Combine(output,name)))png.Save(stream);
    }
}
