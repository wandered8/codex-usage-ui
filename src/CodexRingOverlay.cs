using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

// 控制标题栏额度条及详情的配色。
internal enum OverlayThemePreference { FollowCodex, Light, Dark }

// 在 Codex 标题栏展示额度，悬停预览详情，点击可保持展开 10 秒。
internal sealed class CodexRingOverlay : IDisposable
{
    private readonly System.Windows.Forms.Timer tracker = new System.Windows.Forms.Timer();
    private OverlayWindow floating;
    private OverlayWindow details = new OverlayWindow(false);
    private IntPtr foreground, target;
    // 校验只作用于前台 Codex，延迟到连续两次异常后修复，避免抢占其他应用。
    private long nextLayerCheck;
    private int obscuredFrames;
    // 查找窗口的结果通过独立于浮层 HWND 的 UI 调度器返回。
    private readonly WindowsFormsSynchronizationContext dispatcher;
    private readonly Func<IntPtr, bool> isClientWindow;
    private int? five, week;
    private long? fiveReset, weekReset;
    private int? resetCards;
    private long? resetExpiry;
    private long?[] resetExpirations = new long?[0];
    private string snapshotNote;
    private int lastDpi, detailDpi;
    private bool dirty = true, detailsDirty = true, disposed, candidateScanning;
    // 标题栏左侧为应用菜单预留空间，右侧为窗口按钮预留空间，单位为逻辑像素。
    private const int CaptionMenuSpace = 320;
    private const int CaptionButtonSpace = 160;
    private const int PreferredStripWidth = 144;
    private const int MinimumStripWidth = 136;
    private const int StripHeight = 26;
    // 详情卡宽度以逻辑像素计，跟随显示器 DPI 换算。
    private const int DetailWidth = 228;
    private Rectangle lastBounds, lastDetailsBounds;
    private DateTime nextPresentationWarning;
    // 诊断文件只记录显示状态和窗口坐标，限制大小，方便排查不同客户端版本。
    private const int LayoutLogLimit = 64 * 1024;
    private DateTime retryIdentity;
    private OwnerState lastOwnerState;
    // 原生窗口短暂报告隐藏时保留上一帧，最小化和关闭仍立即收起。
    private readonly OwnerVisibilityGrace ownerVisibility = new OwnerVisibilityGrace();
    // 使用单调时钟计算悬停与离开时间，避免系统时钟变化影响显示。
    private readonly Stopwatch hoverClock = Stopwatch.StartNew();
    private readonly HoverDelay hover = new HoverDelay();
    private bool expanded;
    private bool? detectedDarkTheme;
    private bool darkTheme;
    private OverlayThemePreference themePreference;
    private DateTime nextThemeSample;

    // 启动标题栏额度条并应用从托盘加载的主题偏好。
    public CodexRingOverlay(OverlayThemePreference preference) : this(preference, IsCodexWindow) { }

    private CodexRingOverlay(OverlayThemePreference preference, Func<IntPtr, bool> isClientWindow)
    {
        this.isClientWindow = isClientWindow;
        dispatcher = new WindowsFormsSynchronizationContext();
        floating = CreateStrip();
        SetThemePreference(preference);
        tracker.Interval = 60;
        tracker.Tick += (sender, args) => TrackSafely();
        tracker.Start();
        WriteLayoutLog("monitor-start title-bar owner-recovery");
    }

    // 将额度快照更新同步到横条和已展开的详情。
    public void UpdateValues(int? fiveHour,int? weekly,long? fiveResetAt,long? weekResetAt,int? resetCardCount,long? resetCardExpiresAt,long?[] expirations,string note=null)
    {
        if (snapshotNote != note) { snapshotNote = note; detailsDirty = true; }
        if (five != fiveHour || week != weekly)
        {
            five = fiveHour;
            week = weekly;
            dirty = detailsDirty = true;
        }
        if (fiveReset != fiveResetAt || weekReset != weekResetAt || resetCards != resetCardCount ||
            resetExpiry != resetCardExpiresAt || !resetExpirations.SequenceEqual(expirations))
        {
            fiveReset = fiveResetAt;
            weekReset = weekResetAt;
            resetCards = resetCardCount;
            resetExpiry = resetCardExpiresAt;
            resetExpirations = expirations;
            detailsDirty = true;
        }
    }

    // 点击立即打开并固定详情 10 秒，同一操作也可由辅助技术触发。
    private OverlayWindow CreateStrip()
    {
        var window = new OverlayWindow(true);
        window.ToggleRequested += (sender, args) =>
        {
            SetExpanded(hover.TogglePinned(hoverClock.ElapsedMilliseconds));
            TrackSafely();
        };
        return window;
    }

    // 收起时只隐藏详情，悬停状态变化无需重绘或移动额度条。
    private void SetExpanded(bool value)
    {
        if (expanded == value) return;
        expanded = value;
        if (value) detailsDirty = true;
        if (!value && !details.IsDisposed) details.HidePresentation();
    }

    // 目标窗口不可见或标题栏空间不足时收起浮层。
    private void HideBoth(string reason)
    {
        if (!floating.IsDisposed && floating.IsPresent)
        {
            floating.HidePresentation();
            WriteLayoutLog("hidden " + reason);
        }
        ResetHover();
    }

    private void ResetHover()
    {
        hover.Reset();
        SetExpanded(false);
    }

    // 重试失败的绘制，保留已经提交给系统的位图与窗口位置。
    private void TrackSafely()
    {
        try { Track(); }
        catch (Exception error)
        {
            dirty = true;
            if (DateTime.UtcNow < nextPresentationWarning) return;
            nextPresentationWarning = DateTime.UtcNow.AddSeconds(10);
            WriteLayoutLog("presentation-error " + error.GetType().Name + " 0x" + error.HResult.ToString("X8"));
        }
    }

    // 限量记录浮层状态变更，供实际客户端环境定位闪烁。
    private static void WriteLayoutLog(string message)
    {
        try
        {
            string path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "overlay-layout.log");
            var info = new System.IO.FileInfo(path);
            string line = DateTimeOffset.Now.ToString("O") + " " + message + Environment.NewLine;
            if (info.Exists && info.Length >= LayoutLogLimit) System.IO.File.WriteAllText(path, line);
            else System.IO.File.AppendAllText(path, line);
        }
        catch (System.IO.IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // 通过原生窗口边界定位横条，不读取聊天区域或工具栏控件。
    private void Track()
    {
        if (disposed) return;
        if (floating.IsDisposed) { floating = CreateStrip(); dirty = true; lastBounds = Rectangle.Empty; }
        if (details.IsDisposed)
        {
            details = new OverlayWindow(false);
            detailsDirty = true;
            lastDetailsBounds = Rectangle.Empty;
        }
        IntPtr foregroundWindow = Native.GetForegroundWindow();
        IntPtr active = Native.GetAncestor(foregroundWindow, 3);
        bool foregroundChanged = active != IntPtr.Zero && active != foreground;
        foreground = active;
        OwnerState state = ReadOwnerState(target);
        bool oldOwnerUnavailable = CanReplaceFromDesktop(state);
        bool ownerBecameUnavailable = oldOwnerUnavailable && state != lastOwnerState;
        lastOwnerState = state;
        if (ownerBecameUnavailable) retryIdentity = DateTime.MinValue;
        DateTime now = DateTime.UtcNow;
        if ((oldOwnerUnavailable || active != target) &&
            (ownerBecameUnavailable || foregroundChanged || now >= retryIdentity))
            FindMainWindow(active, state, now);

        if (state == OwnerState.Closed || state == OwnerState.Minimized)
        {
            ownerVisibility.Reset();
            HideBoth(state == OwnerState.Closed ? "owner-closed" : "owner-minimized");
            return;
        }
        bool ownerUnavailable = state != OwnerState.Available;
        if (ownerVisibility.ShouldHide(ownerUnavailable, hoverClock.ElapsedMilliseconds))
            HideBoth(state == OwnerState.Cloaked ? "owner-cloaked" : "owner-hidden");
        if (ownerUnavailable) return;
        Rectangle frame;
        if (!TryReadWindowFrame(target, out frame)) return;
        int dpi = ReadDpi(target);
        Rectangle bounds = TitleBarBounds(frame, dpi);
        if (bounds.IsEmpty) { HideBoth("title-bar-too-narrow"); return; }
        if (foregroundChanged)
        {
            floating.InvalidateLayerRequest();
            details.InvalidateLayerRequest();
            if (active != target && active != floating.Handle && active != details.Handle) ResetHover();
        }
        TrackHover(bounds);
        TrackTheme(frame, bounds, dpi / 96f);
        if (expanded) TrackDetails(bounds, frame, dpi);
        bool wasVisible = floating.IsPresent;
        floating.Attach(target);
        Rectangle nativeBounds = floating.ReadPresentationBounds();
        if (!wasVisible || !floating.HasBitmap || lastDpi != dpi || dirty || nativeBounds.Size != bounds.Size)
        {
            // 分层位图和屏幕坐标一次提交，额度刷新时仍使用同一物理像素位置。
            using (var bitmap = Render(five, week, bounds.Size, dpi, darkTheme))
                floating.SetBitmap(bitmap, bounds.Location);
            floating.AccessibleName = "5 小时剩余额度 " + PercentText(five) + "，每周剩余额度 " + PercentText(week);
            lastDpi = dpi;
            dirty = false;
        }
        else if (bounds.Location != nativeBounds.Location)
        {
            floating.MovePresentation(bounds.Location);
        }
        // 详情在额度条上方，层级正确时不再交替把两个窗口移到最前。
        if (expanded) details.EnsureVisible(floating.Handle);
        floating.EnsureVisible(details.Handle, expanded);
        if (!wasVisible) WriteLayoutLog("shown " + bounds);
        else if (bounds.Size != lastBounds.Size) WriteLayoutLog("resized " + bounds);
        lastBounds = bounds;
        CheckForegroundLayer(foregroundWindow, bounds);
    }

    // Windows 有时仍报告浮层可见，但标题栏的鼠标命中已经落到了宿主。仅在宿主确实处于前台时恢复层级。
    private void CheckForegroundLayer(IntPtr foregroundWindow, Rectangle bounds)
    {
        if (foregroundWindow == IntPtr.Zero || Native.GetAncestor(foregroundWindow, 2) != target || !floating.IsPresent)
        {
            obscuredFrames = 0;
            return;
        }
        long now = hoverClock.ElapsedMilliseconds;
        if (now < nextLayerCheck) return;
        // 正常时降低采样频率，疑似被遮挡时在下一帧复核。
        nextLayerCheck = now + 120;

        int y = bounds.Top + bounds.Height / 2;
        var first = Native.WindowFromPoint(new Native.Point { X = bounds.Left + bounds.Width / 4, Y = y });
        var second = Native.WindowFromPoint(new Native.Point { X = bounds.Left + bounds.Width * 3 / 4, Y = y });
        if (!IsForegroundStripCovered(target, floating.Handle, first, second))
        {
            obscuredFrames = 0;
            return;
        }
        if (++obscuredFrames < 2)
        {
            nextLayerCheck = now;
            return;
        }
        obscuredFrames = 0;
        // 修复后按正常频率继续检查，避免窗口连续调整层级时长时间丢失额度条。
        // 不改变其他应用或 Codex 本身的层级，也不会把浮层设为全局置顶。
        if (Native.GetAncestor(Native.GetForegroundWindow(), 2) != target) return;
        if (floating.RaiseWithoutActivation())
        {
            if (expanded && details.IsPresent) details.RaiseWithoutActivation();
            dirty = true;
            WriteLayoutLog("recovered foreground-layer");
        }
    }

    private static bool IsForegroundStripCovered(IntPtr owner, IntPtr strip, IntPtr first, IntPtr second)
    {
        return first != IntPtr.Zero && second != IntPtr.Zero && first != strip && second != strip &&
            Native.GetAncestor(first, 2) == owner && Native.GetAncestor(second, 2) == owner;
    }

    // 区分最小化与不可用宿主，避免系统最小化单个窗口时自动跳到后台窗口。
    private enum OwnerState { Available, Closed, Minimized, Hidden, Cloaked }

    private static OwnerState ReadOwnerState(IntPtr window)
    {
        if (window == IntPtr.Zero || !Native.IsWindow(window)) return OwnerState.Closed;
        if (Native.IsIconic(window)) return OwnerState.Minimized;
        if (!Native.IsWindowVisible(window)) return OwnerState.Hidden;
        int cloaked;
        return Native.DwmGetWindowAttribute(window, 14, out cloaked, 4) == 0 && cloaked != 0 ?
            OwnerState.Cloaked : OwnerState.Available;
    }

    private static bool CanReplaceFromDesktop(OwnerState state)
    {
        return state == OwnerState.Closed || state == OwnerState.Hidden || state == OwnerState.Cloaked;
    }

    // 旧宿主可用时只随前台切换，失效时也可采用已找到的其他可见主窗口。
    private static bool CanUseReplacement(IntPtr found, IntPtr active, OwnerState current)
    {
        return found != IntPtr.Zero && (found == active || CanReplaceFromDesktop(current));
    }

    // Windows 偶尔短暂报告窗口不可见，只有持续不可见才由应用主动隐藏浮层。
    private sealed class OwnerVisibilityGrace
    {
        private long? unavailableSince;

        public bool ShouldHide(bool unavailable, long elapsedMilliseconds)
        {
            if (!unavailable)
            {
                Reset();
                return false;
            }
            if (!unavailableSince.HasValue) unavailableSince = elapsedMilliseconds;
            return elapsedMilliseconds - unavailableSince.Value >= 240;
        }

        public void Reset()
        {
            unavailableSince = null;
        }
    }

    // 只处理 Codex 可见区域内的悬停，其他窗口盖住额度条时不显示详情。
    private void TrackHover(Rectangle bounds)
    {
        Point cursor = Cursor.Position;
        bool overStrip = floating.IsPresent && bounds.Contains(cursor);
        bool overDetails = details.IsPresent && lastDetailsBounds.Contains(cursor);
        if (overStrip || overDetails)
        {
            IntPtr hit = Native.WindowFromPoint(new Native.Point { X = cursor.X, Y = cursor.Y });
            if (Native.GetAncestor(hit, 2) != target && hit != floating.Handle && hit != details.Handle)
            {
                overStrip = false;
                overDetails = false;
            }
        }
        SetExpanded(hover.Observe(overStrip, overDetails, hoverClock.ElapsedMilliseconds));
    }

    // 快速悬停预览，点击可固定详情。关闭后等鼠标移开，避免立即被悬停重新打开。
    private sealed class HoverDelay
    {
        private long? entryTime, exitTime;
        // 点击固定的截止时间，使用单调时钟毫秒值，空值表示未固定。
        private long? pinnedUntil;
        private bool isOpen, waitForPointerExit;

        public bool Observe(bool overStrip, bool overDetails, long elapsedMilliseconds)
        {
            if (pinnedUntil.HasValue)
            {
                if (elapsedMilliseconds < pinnedUntil.Value) return true;
                Reset();
                waitForPointerExit = overStrip;
                return false;
            }
            if (waitForPointerExit)
            {
                if (overStrip) return false;
                waitForPointerExit = false;
            }
            if (!isOpen)
            {
                if (!overStrip) entryTime = null;
                else
                {
                    if (!entryTime.HasValue) entryTime = elapsedMilliseconds;
                    isOpen = elapsedMilliseconds - entryTime.Value >= 120;
                }
            }
            else if (overStrip || overDetails)
            {
                exitTime = null;
            }
            else
            {
                if (!exitTime.HasValue) exitTime = elapsedMilliseconds;
                if (elapsedMilliseconds - exitTime.Value >= 200) Reset();
            }
            return isOpen;
        }

        // 单击固定 10 秒，期间再次单击可提前收起。
        public bool TogglePinned(long elapsedMilliseconds)
        {
            bool shouldPin = !pinnedUntil.HasValue || elapsedMilliseconds >= pinnedUntil.Value;
            Reset();
            if (shouldPin) pinnedUntil = elapsedMilliseconds + 10000;
            isOpen = shouldPin;
            waitForPointerExit = !shouldPin;
            return isOpen;
        }

        public void Reset()
        {
            entryTime = exitTime = null;
            pinnedUntil = null;
            isOpen = waitForPointerExit = false;
        }
    }

    private static int ReadDpi(IntPtr handle)
    {
        uint dpi = Native.GetDpiForWindow(handle);
        return dpi == 0 ? 96 : (int)dpi;
    }

    // 优先读取 DWM 可见窗口边框，避免最大化窗口的不可见边框引入像素偏移。
    private static bool TryReadWindowFrame(IntPtr handle, out Rectangle frame)
    {
        frame = Rectangle.Empty;
        Native.Rect rect;
        if (Native.DwmGetWindowAttribute(handle, 9, out rect, Marshal.SizeOf(typeof(Native.Rect))) != 0 &&
            !Native.GetWindowRect(handle, out rect)) return false;
        frame = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        return frame.Width > 0 && frame.Height > 0;
    }

    // 横条靠近标题栏右端，窄窗口收紧横条宽度，仍为原生菜单和窗口按钮保留空间。
    internal static Rectangle TitleBarBounds(Rectangle frame, int dpi)
    {
        float scale = dpi / 96f;
        int height = (int)Math.Ceiling(StripHeight * scale);
        int top = frame.Top + (int)Math.Round(3 * scale);
        int leftLimit = frame.Left + (int)Math.Ceiling(CaptionMenuSpace * scale);
        int right = frame.Right - (int)Math.Ceiling(CaptionButtonSpace * scale);
        int width = Math.Min(right - leftLimit, (int)Math.Ceiling(PreferredStripWidth * scale));
        if (width < (int)Math.Ceiling(MinimumStripWidth * scale) || top + height > frame.Bottom)
            return Rectangle.Empty;
        return new Rectangle(right - width, top, width, height);
    }

    // 手动选择立即更新配色；回到自动时，下个跟踪周期重新识别。
    public void SetThemePreference(OverlayThemePreference preference)
    {
        themePreference = preference;
        nextThemeSample = DateTime.MinValue;
        if (preference != OverlayThemePreference.FollowCodex) ApplyTheme(preference == OverlayThemePreference.Dark);
    }

    // 让额度条和详情使用同一主题，下一次绘制时同步刷新。
    private void ApplyTheme(bool useDarkTheme)
    {
        if (darkTheme == useDarkTheme) return;
        darkTheme = useDarkTheme;
        dirty = true;
        detailsDirty = true;
    }

    // 约每秒查看一次可见标题栏。受遮挡时沿用该窗口上次成功识别的主题。
    private void TrackTheme(Rectangle client, Rectangle bounds, float scale)
    {
        if (themePreference != OverlayThemePreference.FollowCodex || DateTime.UtcNow < nextThemeSample) return;
        nextThemeSample = DateTime.UtcNow.AddSeconds(1);
        bool? sampled = SampleTitleBarTheme(target, client, bounds, scale,
            floating.IsPresent ? lastBounds : Rectangle.Empty, details.IsPresent ? lastDetailsBounds : Rectangle.Empty);
        if (sampled.HasValue) detectedDarkTheme = sampled;
        ApplyTheme(detectedDarkTheme ?? IsWindowsAppThemeDark());
    }

    // 标题栏主题尚未成功识别时，用 Windows 的应用主题作为初始配色。
    private static bool IsWindowsAppThemeDark()
    {
        try
        {
            return Object.Equals(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1), 0);
        }
        catch (System.Security.SecurityException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (System.IO.IOException) { return false; }
    }

    // 只取额度条两侧留白的少量颜色值，跳过本程序浮层和其他窗口遮住的位置。
    private static bool? SampleTitleBarTheme(IntPtr owner, Rectangle client, Rectangle bounds, float scale,
        Rectangle currentStrip, Rectangle currentDetails)
    {
        IntPtr dc = Native.GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return null;
        try
        {
            int gutter = Math.Max(2, (int)Math.Round(3 * scale));
            var colors = new List<Color>(6);
            foreach (int x in new[] { bounds.Left - gutter, bounds.Right + gutter })
            {
                for (int row = 1; row <= 3; row++)
                {
                    var point = new Point(x, bounds.Top + bounds.Height * row / 4);
                    if (!client.Contains(point) || currentStrip.Contains(point) || currentDetails.Contains(point)) continue;
                    var hit = Native.WindowFromPoint(new Native.Point { X = point.X, Y = point.Y });
                    if (Native.GetAncestor(hit, 2) != owner) continue;
                    uint color = Native.GetPixel(dc, point.X, point.Y);
                    if (color != UInt32.MaxValue) colors.Add(Color.FromArgb((int)(color & 255), (int)((color >> 8) & 255), (int)((color >> 16) & 255)));
                }
            }
            return ClassifyTheme(colors);
        }
        finally { Native.ReleaseDC(IntPtr.Zero, dc); }
    }

    // 至少三个有效样本且其中三分之二亮暗一致，避免按钮和中间色导致误判。
    private static bool? ClassifyTheme(ICollection<Color> colors)
    {
        if (colors.Count < 3) return null;
        int dark = 0, light = 0;
        foreach (Color color in colors)
        {
            double brightness = 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B;
            if (brightness <= 90) dark++;
            else if (brightness >= 165) light++;
        }
        if (dark * 3 >= colors.Count * 2) return true;
        if (light * 3 >= colors.Count * 2) return false;
        return null;
    }

    // 仅通过进程路径识别官方客户端，不依赖窗口标题或会话内容。
    private static bool IsCodexWindow(IntPtr handle)
    {
        if(handle==IntPtr.Zero||!Native.IsWindow(handle))return false;
        uint processId;Native.GetWindowThreadProcessId(handle,out processId);
        try{using(var process=Process.GetProcessById((int)processId)){if(!String.Equals(process.ProcessName,"ChatGPT",StringComparison.OrdinalIgnoreCase))return false;string executable=process.MainModule.FileName;return executable.IndexOf(@"\OpenAI.Codex_",StringComparison.OrdinalIgnoreCase)>=0&&executable.EndsWith(@"\app\ChatGPT.exe",StringComparison.OrdinalIgnoreCase);}}catch{return false;}
    }
    // 可调整大小的主窗口或独立工作窗口可显示额度，排除工具窗口与透明宠物。
    private static bool IsConventionalMainWindow(bool processMain, int style, int extra)
    {
        const int resizable = 0x40000;
        const int systemMenuAndWindowButtons = 0x80000 | 0x20000 | 0x10000;
        return (style & resizable) != 0 && (extra & (0x80 | 0x80000)) == 0 &&
            (processMain || (style & systemMenuAndWindowButtons) == systemMenuAndWindowButtons);
    }

    private static bool IsMainWindow(IntPtr handle)
    {
        if (ReadOwnerState(handle) != OwnerState.Available || Native.GetWindow(handle, 4) != IntPtr.Zero)
            return false;
        int style = Native.GetWindowLong(handle, -16), extra = Native.GetWindowLong(handle, -20);
        if ((extra & (0x80 | 0x80000)) != 0) return false;
        Rectangle frame;
        int dpi = ReadDpi(handle);
        // 同进程的临时小窗即使有调整大小样式，也不切换成额度条的宿主。
        if (!TryReadWindowFrame(handle, out frame) || frame.Width < Pixels(470, dpi) || frame.Height < Pixels(240, dpi))
            return false;
        try
        {
            uint pid;
            Native.GetWindowThreadProcessId(handle, out pid);
            using (var process = Process.GetProcessById((int)pid))
            {
                return IsConventionalMainWindow(process.MainWindowHandle == handle, style, extra);
            }
        }
        catch { return false; }
    }

    // 优先采用前台 Codex。旧宿主隐藏、关闭或离开桌面时，主动搜索其他可见主窗口。
    private void FindMainWindow(IntPtr active, OwnerState state, DateTime now)
    {
        if (candidateScanning) return;
        candidateScanning = true;
        bool discover = CanReplaceFromDesktop(state);
        bool replacingExisting = target != IntPtr.Zero;
        retryIdentity = now.AddMilliseconds(discover ? (replacingExisting ? 240 : 1000) : 4000);

        Task.Run(() =>
        {
            IntPtr found = IntPtr.Zero;
            try
            {
                if (active != IntPtr.Zero && isClientWindow(active) && IsMainWindow(active)) found = active;
                if (found == IntPtr.Zero && discover)
                    Native.EnumWindows((handle, unused) =>
                    {
                        if (!Native.IsWindowVisible(handle) || !isClientWindow(handle) || !IsMainWindow(handle)) return true;
                        found = handle;
                        return false;
                    }, IntPtr.Zero);
            }
            catch (Exception error)
            {
                WriteLayoutLog("owner-discovery-error " + error.GetType().Name);
            }

            try
            {
                dispatcher.Post(unused => ApplyMainWindow(found, active), null);
            }
            catch (InvalidOperationException)
            {
                // UI 线程已退出时无法继续处理窗口查找结果。
            }
        });
    }

    // 交换宿主时沿用额度位图窗口，重新绑定坐标和层级，无需先隐藏横条。
    private void ApplyMainWindow(IntPtr found, IntPtr scannedForeground)
    {
        candidateScanning = false;
        if (disposed) return;
        IntPtr active = Native.GetAncestor(Native.GetForegroundWindow(), 3);
        if (active != scannedForeground) retryIdentity = DateTime.MinValue;
        if (found == target || ReadOwnerState(found) != OwnerState.Available) return;
        OwnerState previous = ReadOwnerState(target);
        if (!CanUseReplacement(found, active, previous)) return;

        ResetHover();
        target = found;
        ownerVisibility.Reset();
        lastOwnerState = OwnerState.Available;
        obscuredFrames = 0;
        nextLayerCheck = 0;
        detectedDarkTheme = null;
        nextThemeSample = DateTime.MinValue;
        lastBounds = Rectangle.Empty;
        lastDetailsBounds = Rectangle.Empty;
        detailsDirty = true;
        dirty = true;
        WriteLayoutLog("owner-switch previous=" + previous);
        TrackSafely();
    }

    // 在弹出前选择靠近详情区域的 Codex 底色，再以不透明画面绘制可读文字。
    private void TrackDetails(Rectangle bounds, Rectangle frame, int dpi)
    {
        try
        {
            bool needsBitmap = !details.IsPresent || !details.HasBitmap || detailsDirty || detailDpi != dpi;
            var size = needsBitmap ? DetailSize(dpi, snapshotNote, ResetCardLines(resetCards, resetExpirations.Length)) :
                lastDetailsBounds.Size;
            var work = Rectangle.Intersect(frame, Screen.FromRectangle(bounds).WorkingArea);
            var position = DetailBounds(bounds, size, work, Math.Max(4, (int)Math.Round(8 * dpi / 96f)));
            if (position.IsEmpty) { SetExpanded(false); return; }
            details.Attach(target);
            if (needsBitmap)
            {
                Color? surface = themePreference == OverlayThemePreference.FollowCodex ? SampleDetailsSurface(position, frame, dpi) : null;
                using (var bitmap = RenderDetails(five, week, fiveReset, weekReset, resetCards, resetExpiry,
                    resetExpirations, dpi, snapshotNote, darkTheme, surface))
                    details.SetBitmap(bitmap, position.Location);
            }
            else if (position != details.ReadPresentationBounds()) details.MovePresentation(position.Location);
            lastDetailsBounds = position;
            detailsDirty = false;
            detailDpi = dpi;
        }
        catch (Exception error)
        {
            detailsDirty = true;
            SetExpanded(false);
            WriteLayoutLog("details-error " + error.GetType().Name + " 0x" + error.HResult.ToString("X8"));
        }
    }

    // 从详情将要覆盖的区域和周围空白处取样，跳过本程序的浮层及其他窗口。
    private Color? SampleDetailsSurface(Rectangle position, Rectangle frame, int dpi)
    {
        IntPtr dc = Native.GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return null;
        try
        {
            int gutter = Math.Max(3, Pixels(6, dpi));
            var points = new List<Point>();
            for (int row = 1; row <= 4; row++)
            {
                int y = position.Top + position.Height * row / 5;
                points.Add(new Point(position.Left - gutter, y));
                points.Add(new Point(position.Right + gutter, y));
                points.Add(new Point(position.Left + position.Width / 3, y));
                points.Add(new Point(position.Right - position.Width / 3, y));
            }
            var colors = new List<Color>();
            foreach (var point in points)
            {
                if (!frame.Contains(point) || (details.IsPresent && lastDetailsBounds.Contains(point)) ||
                    (floating.IsPresent && lastBounds.Contains(point))) continue;
                var hit = Native.WindowFromPoint(new Native.Point { X = point.X, Y = point.Y });
                if (Native.GetAncestor(hit, 2) != target) continue;
                uint color = Native.GetPixel(dc, point.X, point.Y);
                if (color != UInt32.MaxValue)
                    colors.Add(Color.FromArgb((int)(color & 255), (int)((color >> 8) & 255), (int)((color >> 16) & 255)));
            }
            return PickSurfaceColor(colors, darkTheme);
        }
        finally { Native.ReleaseDC(IntPtr.Zero, dc); }
    }

    // 只采用重复出现且能维持文字对比度的底色，过滤聊天文字和其他前景图形。
    private static Color? PickSurfaceColor(IEnumerable<Color> colors, bool dark)
    {
        var candidates = colors.Where(color =>
        {
            double brightness = 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B;
            return dark ? brightness <= 72 : brightness >= 215;
        });
        var groups = candidates.GroupBy(color => color.ToArgb()).OrderByDescending(group => group.Count());
        var best = groups.FirstOrDefault();
        return best != null && best.Count() >= 3 ? (Color?)Color.FromArgb(best.Key) : null;
    }

    internal static Rectangle DetailBounds(Rectangle strip, Size size, Rectangle work, int gap)
    {
        int center = strip.Left + strip.Width / 2;
        int left = Math.Max(work.Left, Math.Min(center - size.Width / 2, work.Right - size.Width));
        var position = new Rectangle(left, strip.Bottom + gap, size.Width, size.Height);
        return work.Contains(position) ? position : Rectangle.Empty;
    }

    private static string ResetText(long? timestamp){try{return timestamp.HasValue?DateTimeOffset.FromUnixTimeSeconds(timestamp.Value).ToLocalTime().ToString("MM/dd HH:mm")+" 重置":"重置时间暂不可用";}catch{return "重置时间暂不可用";}}
    private static string ExpiryText(long? timestamp){try{return timestamp.HasValue?"最近到期："+DateTimeOffset.FromUnixTimeSeconds(timestamp.Value).ToLocalTime().ToString("MM/dd HH:mm"):"到期时间暂不可用";}catch{return "到期时间暂不可用";}}

    // 集中维护额度条和详情的表面、文字及状态色，额度渐变沿用现有节点。
    private sealed class OverlayPalette
    {
        public Color DetailsBackground, DetailsBorder;
        public Color Text, SecondaryText, WarningText;
        // 三类标题使用固定分类色，与随余额变化的百分比独立。
        public Color FiveHeading, WeekHeading, CardHeading;
        public Color Divider, RingTrack, EmptyRingTrack;
    }

    private static readonly OverlayPalette LightPalette = new OverlayPalette
    {
        DetailsBackground = Color.White,
        DetailsBorder = Color.FromArgb(215,224,231),
        FiveHeading = Color.FromArgb(23,91,170),
        WeekHeading = Color.FromArgb(112,61,163),
        CardHeading = Color.FromArgb(0,112,91),
        Text = Color.FromArgb(37,49,58),
        SecondaryText = Color.FromArgb(83,97,107),
        WarningText = Color.FromArgb(137,86,29),
        Divider = Color.FromArgb(224,231,236),
        RingTrack = Color.FromArgb(219,229,233),
        EmptyRingTrack = Color.FromArgb(238,181,186)
    };

    private static readonly OverlayPalette DarkPalette = new OverlayPalette
    {
        DetailsBackground = Color.FromArgb(26,26,26),
        DetailsBorder = Color.FromArgb(55,56,58),
        FiveHeading = Color.FromArgb(132,193,255),
        WeekHeading = Color.FromArgb(204,168,255),
        CardHeading = Color.FromArgb(99,221,191),
        Text = Color.FromArgb(244,244,244),
        SecondaryText = Color.FromArgb(195,198,202),
        WarningText = Color.FromArgb(245,186,111),
        Divider = Color.FromArgb(74,74,74),
        RingTrack = Color.FromArgb(75,75,75),
        EmptyRingTrack = Color.FromArgb(213,100,110)
    };

    // 给卡片数量和每条到期信息保留足够的行高。
    private static int ResetCardLines(int? cards, int expirationCount)
    {
        return cards > 0 ? Math.Max(1, expirationCount) + (cards > expirationCount && expirationCount > 0 ? 1 : 0) : 0;
    }

    private static int Pixels(int logical, int dpi)
    {
        return (int)Math.Round(logical * dpi / 96f);
    }

    private static Size DetailSize(int dpi, string note, int cardLines)
    {
        return new Size(Pixels(DetailWidth, dpi), Pixels(191 + (note == null ? 0 : 16) + cardLines * 21, dpi));
    }

    // 面板使用已确认的 Codex 底色，字号、分隔线和坐标直接按物理像素绘制。
    internal static Bitmap RenderDetails(int? five, int? week, long? fiveAt, long? weekAt, int? cards, long? expiry,
        long?[] expirations, int dpi, string note = null, bool useDarkTheme = false, Color? surface = null)
    {
        var palette = useDarkTheme ? DarkPalette : LightPalette;
        int lines = ResetCardLines(cards, expirations.Length);
        var size = DetailSize(dpi, note, lines);
        int firstRow = note == null ? 45 : 61;
        var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bitmap))
        using (var format = new StringFormat(StringFormat.GenericTypographic))
        using (var title = new Font("Microsoft YaHei UI", Pixels(15, dpi), FontStyle.Bold, GraphicsUnit.Pixel))
        using (var body = new Font("Microsoft YaHei UI", Pixels(13, dpi), FontStyle.Bold, GraphicsUnit.Pixel))
        using (var secondary = new Font("Microsoft YaHei UI", Pixels(12, dpi), FontStyle.Regular, GraphicsUnit.Pixel))
        using (var value = new Font("Microsoft YaHei UI", Pixels(22, dpi), FontStyle.Bold, GraphicsUnit.Pixel))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using (var outline = Round(new RectangleF(0.5f, 0.5f, size.Width - 1, size.Height - 1), Pixels(12, dpi)))
            using (var background = new SolidBrush(surface ?? palette.DetailsBackground))
            using (var border = new Pen(palette.DetailsBorder))
            {
                g.FillPath(background, outline);
                g.DrawPath(border, outline);
            }

            int left = Pixels(16, dpi);
            int right = size.Width - left;
            DrawDetailText(g, "Codex 剩余额度", left, Pixels(13, dpi), title, palette.Text, format);
            if (note != null)
                DrawDetailText(g, note, left, Pixels(37, dpi), secondary, palette.WarningText, format);

            DrawQuotaRow(g, "5 小时额度", five, fiveAt, firstRow, dpi, left, right, body, secondary, value, palette, palette.FiveHeading, format);
            DrawQuotaRow(g, "每周额度", week, weekAt, firstRow + 54, dpi, left, right, body, secondary, value, palette, palette.WeekHeading, format);

            string cardSummary = cards > 0 ? "可用重置卡：" + cards.Value + " 张" :
                cards == 0 ? "暂无可用重置卡" : "重置卡信息暂不可用";
            DrawDetailText(g, cardSummary, left, Pixels(firstRow + 111, dpi), body, palette.CardHeading, format);
            if (cards > 0)
            {
                int row = firstRow + 134;
                for (int index = 0; index < expirations.Length; index++)
                {
                    string time = ExpiryText(expirations[index]).Replace("最近到期：", "");
                    var entry = "第 " + (index + 1) + " 张：" + time + (expirations[index].HasValue ? " 到期" : "");
                    DrawDetailText(g, entry, left, Pixels(row, dpi), secondary, palette.SecondaryText, format);
                    row += 21;
                }
                if (expirations.Length == 0)
                    DrawDetailText(g, "到期信息暂不可用", left, Pixels(row, dpi), secondary, palette.SecondaryText, format);
                else if (cards > expirations.Length)
                    DrawDetailText(g, "其余 " + (cards.Value - expirations.Length) + " 张未返回到期时间", left,
                        Pixels(row, dpi), secondary, palette.SecondaryText, format);
            }
        }
        return bitmap;
    }

    // 额度百分比右对齐，颜色与标题栏的进度圆环对应。
    private static void DrawQuotaRow(Graphics g, string label, int? percent, long? resetAt, int row, int dpi, int left,
        int right, Font body, Font secondary, Font value, OverlayPalette palette, Color heading, StringFormat format)
    {
        DrawDetailText(g, label, left, Pixels(row, dpi), body, heading, format);
        DrawDetailText(g, ResetText(resetAt), left, Pixels(row + 23, dpi), secondary, palette.SecondaryText, format);
        format.Alignment = StringAlignment.Far;
        Color accent = percent.HasValue ? MeterColor(percent.Value) : palette.SecondaryText;
        if (percent.HasValue && palette == LightPalette)
            accent = Color.FromArgb(accent.R * 2 / 3, accent.G * 2 / 3, accent.B * 2 / 3);
        DrawDetailText(g, PercentText(percent), right, Pixels(row + 1, dpi), value, accent, format);
        format.Alignment = StringAlignment.Near;
        using (var divider = new SolidBrush(palette.Divider))
            g.FillRectangle(divider, left, Pixels(row + 45, dpi), right - left, 1);
    }

    private static void DrawDetailText(Graphics g, string text, int x, int y, Font font, Color color, StringFormat format)
    {
        using (var brush = new SolidBrush(color))
            g.DrawString(text, font, brush, new PointF(x, y), format);
    }

    // 让 Codex 标题栏原色透出。可点击区域保留 1/255 的不透明度，避免全透明像素无法命中。
    internal static Bitmap Render(int? five, int? week, Size size, int dpi, bool useDarkTheme)
    {
        var palette = useDarkTheme ? DarkPalette : LightPalette;
        float scale = dpi / 96f;
        int centerY = size.Height / 2;
        var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shape = Round(new RectangleF(0.5f, 0.5f, size.Width - 1, size.Height - 1), Pixels(10, dpi)))
            using (var hitArea = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
                g.FillPath(hitArea, shape);

            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using (var label = new Font("Microsoft YaHei UI", Pixels(10, dpi), FontStyle.Bold, GraphicsUnit.Pixel))
            using (var value = new Font("Microsoft YaHei UI", Pixels(13, dpi), FontStyle.Bold, GraphicsUnit.Pixel))
            using (var format = new StringFormat(StringFormat.GenericTypographic))
            using (var labelBrush = new SolidBrush(palette.Text))
            using (var valueBrush = new SolidBrush(palette.Text))
            {
                format.LineAlignment = StringAlignment.Center;
                int valueOffset = Pixels(25, dpi);
                var groups = MeterGroupPositions(g, size.Width, dpi, value, format);
                int inset = groups.X, weekX = groups.Y;
                float ringCenterOffset = (20 * scale + Math.Max(2, (float)Math.Round(2 * scale))) / 2;
                DrawProgressRing(g, five, inset, centerY, palette, scale, 20);
                DrawProgressRing(g, week, weekX, centerY, palette, scale, 20);
                format.Alignment = StringAlignment.Center;
                g.DrawString("5h", label, labelBrush, new PointF(inset + ringCenterOffset, centerY), format);
                g.DrawString("周", label, labelBrush, new PointF(weekX + ringCenterOffset, centerY), format);
                format.Alignment = StringAlignment.Near;
                g.DrawString(PercentText(five), value, valueBrush, new PointF(inset + valueOffset, centerY), format);
                g.DrawString(PercentText(week), value, valueBrush, new PointF(weekX + valueOffset, centerY), format);
            }
        }
        return bitmap;
    }

    // 按百分比最大宽度预留，每组之间只留少量空隙，读数从 99% 到 100% 时位置不跳动。
    private static Point MeterGroupPositions(Graphics g, int stripWidth, int dpi, Font value, StringFormat format)
    {
        int groupWidth = Pixels(25, dpi) + (int)Math.Ceiling(g.MeasureString("100%", value, PointF.Empty, format).Width);
        int spacing = Pixels(6, dpi);
        int left = Math.Max(1, (stripWidth - (2 * groupWidth + spacing)) / 2);
        return new Point(left, left + groupWidth + spacing);
    }

    private static string PercentText(int? value)
    {
        return value.HasValue ? value.Value + "%" : "—";
    }

    // 圆弧长度随剩余百分比变化。零额度显示淡红底环，未知额度显示中性底环。
    private static void DrawProgressRing(Graphics g, int? value, float x, float centerY, OverlayPalette palette, float scale = 1, int logicalDiameter = 14)
    {
        float diameter = logicalDiameter * scale;
        float stroke = Math.Max(2, (float)Math.Round(2 * scale));
        var ring = new RectangleF(x + stroke / 2, centerY - diameter / 2, diameter, diameter);
        using (var track = new Pen(value == 0 ? palette.EmptyRingTrack : palette.RingTrack, stroke))
            g.DrawEllipse(track, ring);
        if (value > 0)
        {
            using (var progress = new Pen(MeterColor(value.Value), stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                if (value >= 100) g.DrawEllipse(progress, ring);
                else g.DrawArc(progress, ring, -90, value.Value * 3.6f);
            }
        }
    }

    // 按用户确认的节点插值：中间蓝色区间保留原有 60% 蓝色。
    private static readonly int[,] ColorStops={{10,220,53,65},{25,233,110,48},{35,225,151,47},{40,211,140,100},{45,132,129,180},{50,42,119,215},{60,52,153,222},{80,38,176,219},{90,34,197,125}};
    private static Color MeterColor(int value)
    {
        value=Math.Max(10,Math.Min(90,value));int index=1;
        while(index<ColorStops.GetLength(0)-1&&value>ColorStops[index,0])index++;
        double ratio=(double)(value-ColorStops[index-1,0])/(ColorStops[index,0]-ColorStops[index-1,0]);
        return Color.FromArgb((int)Math.Floor(ColorStops[index-1,1]+(ColorStops[index,1]-ColorStops[index-1,1])*ratio+0.5),
            (int)Math.Floor(ColorStops[index-1,2]+(ColorStops[index,2]-ColorStops[index-1,2])*ratio+0.5),
            (int)Math.Floor(ColorStops[index-1,3]+(ColorStops[index,3]-ColorStops[index-1,3])*ratio+0.5));
    }
    private static GraphicsPath Round(RectangleF r,float radius){var p=new GraphicsPath();float d=radius*2;p.AddArc(r.Left,r.Top,d,d,180,90);p.AddArc(r.Right-d,r.Top,d,d,270,90);p.AddArc(r.Right-d,r.Bottom-d,d,d,0,90);p.AddArc(r.Left,r.Bottom-d,d,d,90,90);p.CloseFigure();return p;}
    public void Dispose(){disposed=true;tracker.Stop();tracker.Dispose();dispatcher.Dispose();floating.Dispose();details.Dispose();}

    // 自检仅创建自己的分层测试窗口，不访问或修改真实客户端。
    internal static void SelfTest(string directory)
    {
        System.IO.Directory.CreateDirectory(directory);
        TestThemes(directory);
        if (!IsConventionalMainWindow(true, 0x40000, 0) ||
            IsConventionalMainWindow(false, 0x40000, 0) ||
            IsConventionalMainWindow(true, 0, 0) ||
            IsConventionalMainWindow(true, 0x40000, 0x80000) ||
            IsConventionalMainWindow(true, 0x40000, 0x80))
            throw new Exception("标准主窗口与透明宠物窗口识别");
        if (MeterColor(0) != Color.FromArgb(220,53,65) || MeterColor(55) != Color.FromArgb(47,136,219) ||
            MeterColor(100) != Color.FromArgb(34,197,125))
            throw new Exception("额度提示色边界");
        TestTitleBarPlacement();
        TestProgressRing(directory);
        TestHoverDelay();
        TestOwnerVisibilityGrace();
        TestOwnerReplacement();
        TestForegroundLayerRecovery();
        TestOverlaySurfaceRecovery();
        TestNativePresentation();

        // 原生点击和辅助功能均可固定详情，详情面板本身允许鼠标穿透。
        using (var strip = new OverlayWindow(true))
        using (var popup = new OverlayWindow(false))
        using (var image = Render(100, 57, new Size(PreferredStripWidth, StripHeight), 96, true))
        {
            const int requiredStyles = 0x80000 | 0x80 | 0x08000000;
            if ((Native.GetWindowLong(strip.Handle, -20) & (requiredStyles | 0x20)) != requiredStyles ||
                (Native.GetWindowLong(popup.Handle, -20) & (requiredStyles | 0x20)) != (requiredStyles | 0x20))
                throw new Exception("额度条接收点击，详情保持鼠标穿透");
            strip.SetBitmap(image, new Point(-32000, -32000));
            strip.EnsureVisible();
            int toggles = 0;
            strip.ToggleRequested += (sender, args) => toggles++;
            var point = new IntPtr(12 | (12 << 16));
            if (Native.SendMessage(strip.Handle, 0x21, IntPtr.Zero, IntPtr.Zero) != new IntPtr(3))
                throw new Exception("额度条点击应保留客户端焦点");
            Native.SendMessage(strip.Handle, 0x201, new IntPtr(1), point);
            Native.SendMessage(strip.Handle, 0x202, IntPtr.Zero, point);
            if (toggles != 1) throw new Exception("原生点击切换额度详情");
            strip.AccessibilityObject.DoDefaultAction();
            if (toggles != 2) throw new Exception("辅助功能切换额度详情");
        }

        using(var tooltip=RenderDetails(79,86,1793870400,1794460800,2,1795070400,new long?[]{1795070400,1795156800},144)){
            if(tooltip.Height != Pixels(191 + 2 * 21, 144))throw new Exception("多张重置卡逐行展示");
            tooltip.Save(System.IO.Path.Combine(directory,"details-light.png"));
            using(var window=new OverlayWindow(false)){
                window.SetBitmap(tooltip);window.Location=new Point(-32000,-32000);window.EnsureVisible();window.Hide();window.EnsureVisible();
                if(!Native.IsWindowVisible(window.Handle))throw new Exception("原生可见性恢复");
            }
        }
        using(var noCards=RenderDetails(null,null,null,null,0,null,new long?[0],144))if(noCards.Height != Pixels(191, 144))throw new Exception("无卡提示收起到期信息");
        // 用自有的离屏窗口模拟客户端、圆环和遮挡应用，验证失焦后的真实原生层级。
        IntPtr foregroundBefore=Native.GetForegroundWindow();
        using(var owner=new OverlayWindow(false))using(var ring=new OverlayWindow(false))using(var popup=new OverlayWindow(false))using(var cover=new OverlayWindow(false))using(var image=Render(50, 80, new Size(PreferredStripWidth, StripHeight), 96, false)) {
            foreach(var window in new[]{owner,ring,popup,cover}){window.SetBitmap(image);window.Location=new Point(-32000,-32000);}
            owner.EnsureVisible();ring.Attach(owner.Handle);ring.EnsureVisible();cover.EnsureVisible();ring.EnsureVisible(popup.Handle);
            bool coverAboveRing=false;var above=Native.GetWindow(ring.Handle,3);for(int i=0;i<512&&above!=IntPtr.Zero;i++,above=Native.GetWindow(above,3))if(above==cover.Handle){coverAboveRing=true;break;}
            if(!Native.IsWindowVisible(ring.Handle)||!coverAboveRing||Native.GetWindow(ring.Handle,4)!=owner.Handle)throw new Exception("失焦后应保留圆环且位于遮挡窗口下方");
            popup.Attach(owner.Handle);popup.EnsureVisible(ring.Handle);ring.EnsureVisible(popup.Handle);popup.EnsureVisible(ring.Handle);
            bool coverAbovePopup=false;above=Native.GetWindow(popup.Handle,3);for(int i=0;i<512&&above!=IntPtr.Zero;i++,above=Native.GetWindow(above,3))if(above==cover.Handle){coverAbovePopup=true;break;}
            if(!coverAbovePopup||Native.GetWindow(ring.Handle,3)!=popup.Handle)throw new Exception("提示和圆环的遮挡层级错误");
            Native.SetWindowPos(cover.Handle,new IntPtr(-1),0,0,0,0,0x213);ring.EnsureVisible(popup.Handle);popup.EnsureVisible(ring.Handle);
            if((Native.GetWindowLong(ring.Handle,-20)&8)!=0||(Native.GetWindowLong(popup.Handle,-20)&8)!=0)throw new Exception("浮层意外变为全局置顶");
        }
        if(Native.GetForegroundWindow()!=foregroundBefore)throw new Exception("浮层层级校正抢占焦点");
        System.IO.File.WriteAllText(System.IO.Path.Combine(directory,"overlay-test.txt"),"PASS: theme detection, light/dark rendering, layered/click-through/no-activate, DPI, transparent title bar, fast hover and click-to-pin, labeled color-changing rings, native pixel details, compact meter spacing, native handle and visibility recovery, owner replacement, foreground-layer recovery, accessibility, owner attachment, Z order, foreground unchanged. Only synthetic windows; no Codex interaction.");
    }

    // 验证标题栏靠右布局、原生控件避让、窗口平移及详情向下展开。
    private static void TestTitleBarPlacement()
    {
        foreach (int dpi in new[] { 96, 120, 144 })
        {
            float scale = dpi / 96f;
            var frame = new Rectangle(-260, 30, (int)(1140 * scale), (int)(900 * scale));
            var strip = TitleBarBounds(frame, dpi);
            if (strip.IsEmpty || !frame.Contains(strip) || strip.Left < frame.Left + 320 * scale ||
                strip.Right != frame.Right - (int)Math.Ceiling(160 * scale) || strip.Bottom > frame.Top + 32 * scale ||
                strip.Width != (int)Math.Ceiling(PreferredStripWidth * scale))
                throw new Exception("标题栏横条应靠右并避让原生控件");
            var translated = frame;
            translated.Offset(305, -60);
            var moved = TitleBarBounds(translated, dpi);
            if (moved.X - strip.X != 305 || moved.Y - strip.Y != -60 || moved.Size != strip.Size)
                throw new Exception("额度条应随窗口平移");
            var smaller = new Rectangle(frame.Location, new Size((int)Math.Ceiling(620 * scale), frame.Height));
            var clamped = TitleBarBounds(smaller, dpi);
            if (clamped.IsEmpty || clamped.Left != smaller.Left + (int)Math.Ceiling(320 * scale) ||
                clamped.Right > smaller.Right - 160 * scale || clamped.Width >= strip.Width)
                throw new Exception("较窄窗口应优先保留菜单和窗口按钮");
            var narrow = new Rectangle(frame.Location, new Size((int)(570 * scale), frame.Height));
            if (!TitleBarBounds(narrow, dpi).IsEmpty)
                throw new Exception("标题栏空间不足时应保留原生控件");

            int gap = (int)Math.Ceiling(8 * scale);
            var detailSize = new Size((int)(236 * scale), (int)(212 * scale));
            var detail = DetailBounds(strip, detailSize, frame, gap);
            if (detail.IsEmpty || !frame.Contains(detail) || detail.Top != strip.Bottom + gap ||
                detail.Left + detail.Width / 2 != strip.Left + strip.Width / 2)
                throw new Exception("详情应在标题栏额度条下方居中展开");
        }
    }

    // 验证短悬停、离开、立即点击固定，以及再次点击后不被悬停立刻打开。
    private static void TestHoverDelay()
    {
        var state = new HoverDelay();
        if (state.Observe(true, false, 0) || state.Observe(false, false, 60) ||
            state.Observe(true, false, 100) || state.Observe(true, false, 219) ||
            !state.Observe(true, false, 220))
            throw new Exception("悬停满 120 毫秒后应显示详情");
        if (!state.Observe(false, false, 270) || !state.Observe(false, true, 380) ||
            !state.Observe(false, false, 500) || !state.Observe(false, false, 699) ||
            state.Observe(false, false, 700))
            throw new Exception("经过间距时应保持显示，离开后自动收起");
        state.Observe(true, false, 800);
        if (!state.TogglePinned(850) || !state.Observe(false, false, 1500))
            throw new Exception("单击应立即显示并固定详情");
        if (state.TogglePinned(2500) || state.Observe(true, false, 2600) || state.Observe(true, false, 3000))
            throw new Exception("再次点击应收起详情，停留原地时不重新打开");
        state.Observe(false, false, 3100);
        if (state.Observe(true, false, 3200) || !state.Observe(true, false, 3320) ||
            !state.TogglePinned(3400) || !state.Observe(false, false, 4000))
            throw new Exception("悬停已展开时点击应固定详情");
        state.Reset();
        if (state.Observe(false, false, 4500))
            throw new Exception("切换窗口应清除固定状态");
        if (!state.TogglePinned(5000) || !state.Observe(false, true, 14999) ||
            state.Observe(true, false, 15000) || state.Observe(true, false, 15300) ||
            state.Observe(false, false, 15400) || state.Observe(true, false, 15500) ||
            !state.Observe(true, false, 15620))
            throw new Exception("固定满 10 秒收起，移出后可重新悬停");
    }

    // 验证短暂不可见不会隐藏浮层，真实的持续隐藏会收起。
    private static void TestOwnerVisibilityGrace()
    {
        var state = new OwnerVisibilityGrace();
        if (state.ShouldHide(true, 100) || state.ShouldHide(true, 160) || state.ShouldHide(false, 200) ||
            state.ShouldHide(true, 300) || state.ShouldHide(true, 539) ||
            !state.ShouldHide(true, 540) || state.ShouldHide(false, 620))
            throw new Exception("窗口可见性应容忍短暂抖动，并在稳定状态下恢复");
    }

    // 确认可见主窗口被隐藏后可迁移到背景候选，同时保留用户对最小化的预期。
    private static void TestOwnerReplacement()
    {
        var replacement = new IntPtr(7);
        var otherForeground = new IntPtr(8);
        if (!CanUseReplacement(replacement, otherForeground, OwnerState.Hidden) ||
            !CanUseReplacement(replacement, otherForeground, OwnerState.Cloaked) ||
            !CanUseReplacement(replacement, otherForeground, OwnerState.Closed) ||
            !CanUseReplacement(replacement, replacement, OwnerState.Minimized) ||
            CanUseReplacement(replacement, otherForeground, OwnerState.Minimized) ||
            CanUseReplacement(replacement, otherForeground, OwnerState.Available) ||
            CanUseReplacement(IntPtr.Zero, otherForeground, OwnerState.Hidden))
            throw new Exception("宿主切换策略错误");
    }

    // 两个采样均命中宿主才修复，独立覆盖窗口不应被绕过。
    private static void TestForegroundLayerRecovery()
    {
        using (var owner = new OverlayWindow(false))
        using (var strip = new OverlayWindow(true))
        using (var other = new OverlayWindow(false))
        {
            if (!IsForegroundStripCovered(owner.Handle, strip.Handle, owner.Handle, owner.Handle) ||
                IsForegroundStripCovered(owner.Handle, strip.Handle, owner.Handle, strip.Handle) ||
                IsForegroundStripCovered(owner.Handle, strip.Handle, owner.Handle, other.Handle))
                throw new Exception("前台层级检测应排除正常命中和其他窗口");
            using (var image = Render(80, 97, new Size(PreferredStripWidth, StripHeight), 96, true))
            {
                strip.SetBitmap(image, new Point(-1100, -1000));
                strip.EnsureVisible();
                IntPtr active = Native.GetForegroundWindow();
                if (!strip.RaiseWithoutActivation() || (Native.GetWindowLong(strip.Handle, -20) & 8) != 0 ||
                    Native.GetForegroundWindow() != active)
                    throw new Exception("恢复浮层时不得获得焦点或设为全局置顶");
            }
        }
    }

    // 显示、隐藏及重建原生窗口后检查位图和宿主重新绑定。
    private static void TestOverlaySurfaceRecovery()
    {
        using (var owner = new OverlayWindow(false))
        using (var strip = new OverlayWindow(true))
        using (var image = Render(80, 97, new Size(PreferredStripWidth, StripHeight), 96, true))
        {
            var point = new Point(-1100, -1000);
            owner.SetBitmap(image, new Point(-1200, -1200));
            owner.EnsureVisible();
            strip.Attach(owner.Handle);
            strip.SetBitmap(image, point);
            strip.EnsureVisible();
            if (!strip.IsPresent || !strip.HasBitmap ||
                strip.ReadPresentationBounds() != new Rectangle(point, image.Size))
                throw new Exception("初始化原生浮层失败");
            var oldHandle = strip.Handle;
            strip.RecreatePresentationHandle();
            if (strip.Handle == oldHandle || strip.HasBitmap)
                throw new Exception("新的原生窗口不得沿用旧位图缓存");
            strip.Attach(owner.Handle);
            strip.SetBitmap(image, point);
            strip.EnsureVisible();
            if (!strip.IsPresent || !strip.HasBitmap || Native.GetWindow(strip.Handle, 4) != owner.Handle ||
                strip.ReadPresentationBounds() != new Rectangle(point, image.Size))
                throw new Exception("重建原生窗口后未恢复显示");
        }
    }

    // 使用真实分层窗口反复模拟详情开合，验证重绘后的像素坐标和稳定层级。
    private static void TestNativePresentation()
    {
        IntPtr foregroundBefore = Native.GetForegroundWindow();
        using (var owner = new OverlayWindow(false))
        using (var strip = new OverlayWindow(true))
        using (var popup = new OverlayWindow(false))
        {
            var origin = new Point(-1200, -1200);
            var frame = new Rectangle(origin, new Size(1500, 600));
            using (var background = new Bitmap(frame.Width, frame.Height))
                owner.SetBitmap(background, origin);
            owner.EnsureVisible();
            strip.Attach(owner.Handle);
            popup.Attach(owner.Handle);

            foreach (int dpi in new[] { 96, 120, 144 })
            {
                var bounds = TitleBarBounds(frame, dpi);
                using (var stripImage = Render(92, 56, bounds.Size, dpi, true))
                using (var detailsImage = RenderDetails(92, 56, null, null, 0, null, new long?[0], dpi, null, true))
                {
                    strip.SetBitmap(stripImage, bounds.Location);
                    for (int i = 0; i < 12; i++)
                    {
                        bool open = i % 2 == 1;
                        if (open)
                        {
                            var popupBounds = DetailBounds(bounds, detailsImage.Size, frame, 8);
                            popup.SetBitmap(detailsImage, popupBounds.Location);
                            popup.EnsureVisible(strip.Handle);
                            if (popup.IsPresent && !strip.IsPresent)
                                throw new Exception("详情展开时横条仍应可见");
                        }
                        else popup.HidePresentation();
                        strip.EnsureVisible(popup.Handle, open);
                        if (open && OverlayWindow.PreviousVisible(strip.Handle) != popup.Handle)
                            throw new Exception("展开的详情必须在横条上一层");

                        Native.Rect actual;
                        if (!Native.GetWindowRect(strip.Handle, out actual) ||
                            Rectangle.FromLTRB(actual.Left, actual.Top, actual.Right, actual.Bottom) != bounds ||
                            !strip.IsPresent)
                            throw new Exception("详情开合时横条的原生位置、尺寸或可见性变化");
                        bool popupMoved = open && popup.EnsureVisible(strip.Handle);
                        bool stripMoved = strip.EnsureVisible(popup.Handle, open);
                        if (popupMoved || stripMoved)
                            throw new Exception("层级正确后不应继续调整窗口层级 " +
                                dpi + " " + i + " popup=" + popupMoved + " strip=" + stripMoved +
                                " ownerPrev=" + Native.GetWindow(owner.Handle, 3) +
                                " strip=" + strip.Handle + " stripPrev=" + Native.GetWindow(strip.Handle, 3) +
                                " popup=" + popup.Handle + " popupPrev=" + Native.GetWindow(popup.Handle, 3));
                    }
                }
            }
        }
        if (Native.GetForegroundWindow() != foregroundBefore) throw new Exception("详情开合不应获取焦点");
    }

    // 从圆环顶部、底部及中心取样，区分完整进度、部分进度、空额度和未知额度。
    private static void TestProgressRing(string directory)
    {
        using (var bitmap = new Bitmap(80, 20))
        {
            using (var g = Graphics.FromImage(bitmap))
            {
                DrawProgressRing(g, 100, 1, 10, DarkPalette);
                DrawProgressRing(g, 25, 21, 10, DarkPalette);
                DrawProgressRing(g, 0, 41, 10, DarkPalette);
                DrawProgressRing(g, null, 61, 10, DarkPalette);
            }
            if (bitmap.GetPixel(9, 3).ToArgb() != MeterColor(100).ToArgb() || bitmap.GetPixel(9, 10).A != 0 ||
                bitmap.GetPixel(29, 3).ToArgb() != MeterColor(25).ToArgb() ||
                bitmap.GetPixel(29, 17).ToArgb() != DarkPalette.RingTrack.ToArgb() ||
                bitmap.GetPixel(49, 3).ToArgb() != DarkPalette.EmptyRingTrack.ToArgb() ||
                bitmap.GetPixel(69, 3).ToArgb() != DarkPalette.RingTrack.ToArgb())
                throw new Exception("两种额度应使用与百分比相符的独立进度圆环");
        }
        using (var compact = Render(100, 100, new Size(MinimumStripWidth, StripHeight), 96, true))
            compact.Save(System.IO.Path.Combine(directory, "overlay-dark-compact.png"));
    }

    // 用受控样本检查亮暗判断、遮挡回退和两种配色在不同 DPI 下的位图输出。
    private static void TestThemes(string directory)
    {
        var dark = Color.FromArgb(25,27,28);
        var light = Color.FromArgb(245,246,247);
        if (PickSurfaceColor(new[] { dark, dark, light, dark }, true) != dark ||
            PickSurfaceColor(new[] { light, light, dark, light }, false) != light ||
            PickSurfaceColor(new[] { dark, dark, light }, true) != null)
            throw new Exception("详情底色应匹配稳定的背景样本");

        if (ClassifyTheme(new[]{dark,dark,dark,dark,light,light}) != true ||
            ClassifyTheme(new[]{light,light,light,light,dark,dark}) != false ||
            ClassifyTheme(new[]{dark,dark,light,light,Color.Gray}) != null ||
            ClassifyTheme(new[]{dark,dark}) != null ||
            ClassifyTheme(new Color[0]) != null)
            throw new Exception("标题栏主题采样判定");

        foreach (int dpi in new[]{96,120,144})
        {
            var size = new Size((int)Math.Ceiling(PreferredStripWidth * dpi / 96f), (int)Math.Ceiling(StripHeight * dpi / 96f));
            using(var ringLight = Render(92, 66, size, dpi, false))
            using(var ringDark = Render(92, 66, size, dpi, true))
            using(var detailsLight = RenderDetails(92,66,null,null,0,null,new long?[0],dpi,"更新延迟"))
            using(var detailsDark = RenderDetails(92,66,null,null,0,null,new long?[0],dpi,"更新延迟",true))
            {
                if (ringLight.Size != ringDark.Size || detailsLight.Size != detailsDark.Size ||
                    ringLight.GetPixel(ringLight.Width/2, ringLight.Height/2).A != 1 ||
                    ringDark.GetPixel(ringDark.Width/2, ringDark.Height/2).A != 1 ||
                    detailsLight.GetPixel(detailsLight.Width/2,detailsLight.Height-12).R < 220 ||
                    detailsDark.GetPixel(detailsDark.Width/2,detailsDark.Height-12).R > 60 ||
                    detailsDark.GetPixel(detailsDark.Width/2,detailsDark.Height-12).A != 255 ||
                    ringDark.GetPixel(0,0).A != 0 || detailsDark.GetPixel(0,0).A != 0)
                    throw new Exception("主题切换应更新配色并保留圆角及布局");
                using (var sampled = RenderDetails(92, 66, null, null, 0, null, new long?[0], dpi, null, true, dark))
                    if (sampled.GetPixel(sampled.Width / 2, sampled.Height - 12).ToArgb() != dark.ToArgb())
                        throw new Exception("详情底色应按采样色绘制为全不透明像素");
                if (dpi == 144)
                {
                    using (var preview = Render(92, 57, size, dpi, true))
                        preview.Save(System.IO.Path.Combine(directory,"overlay-dark.png"));
                    detailsDark.Save(System.IO.Path.Combine(directory,"details-dark.png"));
                }
            }
        }
    }

    // 额度条接收点击，详情允许鼠标穿透，两个窗口都不获取 Codex 焦点。
    private sealed class OverlayWindow : Form
    {
        private IntPtr owner, requestedPredecessor;
        private bool hasLayerRequest;
        private long lastLayerRequest;
        private readonly bool summary;
        public bool HasBitmap { get; private set; }
        private bool pressed;
        public event EventHandler ToggleRequested;

        public OverlayWindow(bool summary)
        {
            this.summary = summary;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            if (summary)
            {
                AccessibleRole = AccessibleRole.PushButton;
                Cursor = Cursors.Hand;
            }
            var handle = Handle;
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x80000 | 0x80 | 0x08000000;
                if (!summary) parameters.ExStyle |= 0x20;
                return parameters;
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (summary && message.Msg == 0x21) // WM_MOUSEACTIVATE
            {
                message.Result = new IntPtr(3); // MA_NOACTIVATE
                return;
            }
            base.WndProc(ref message);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            pressed = summary && e.Button == MouseButtons.Left;
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            bool shouldToggle = pressed && e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location);
            pressed = false;
            base.OnMouseUp(e);
            if (shouldToggle) RequestToggle();
        }

        // 鼠标和辅助技术共用同一入口，避免两种操作的固定状态不同步。
        private void RequestToggle()
        {
            if (summary && IsPresent && ToggleRequested != null)
                ToggleRequested(this, EventArgs.Empty);
        }

        protected override AccessibleObject CreateAccessibilityInstance()
        {
            return summary ? new StripAccessibleObject(this) : base.CreateAccessibilityInstance();
        }

        private sealed class StripAccessibleObject : ControlAccessibleObject
        {
            private readonly OverlayWindow window;
            public StripAccessibleObject(OverlayWindow window) : base(window) { this.window = window; }
            public override string DefaultAction { get { return "展开或收起额度详情"; } }
            public override void DoDefaultAction()
            {
                if (window.InvokeRequired) window.BeginInvoke(new Action(window.RequestToggle));
                else window.RequestToggle();
            }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            // Windows 可能销毁附属 HWND；后续新 HWND 必须重新绑定宿主并上传分层位图。
            HasBitmap = false;
            owner = IntPtr.Zero;
            InvalidateLayerRequest();
            base.OnHandleDestroyed(e);
        }

        // 自检主动重建 HWND，以验证系统重建后没有沿用旧表面。
        public void RecreatePresentationHandle()
        {
            RecreateHandle();
        }

        public Rectangle ReadPresentationBounds()
        {
            Native.Rect rect;
            if (!IsHandleCreated || !Native.GetWindowRect(Handle, out rect)) return Rectangle.Empty;
            return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        }

        public void InvalidateLayerRequest()
        {
            hasLayerRequest = false;
        }

        public void Attach(IntPtr target)
        {
            if (owner == target) return;
            if (IntPtr.Size == 8) Native.SetWindowLongPtr(Handle, -8, target);
            else Native.SetWindowLong(Handle, -8, target.ToInt32());
            owner = target;
            hasLayerRequest = false;
        }
        public bool IsPresent { get { return IsHandleCreated && Native.IsWindowVisible(Handle); } }

        public void HidePresentation()
        {
            if (IsPresent) Native.ShowWindow(Handle, 0);
            hasLayerRequest = false;
        }

        // 窗口可见且层级正确时不重复设置，保持详情在横条上面。
        public bool EnsureVisible(IntPtr companion = default(IntPtr), bool belowCompanion = false)
        {
            if (!IsPresent)
            {
                Native.ShowWindow(Handle, 4);
                hasLayerRequest = false;
            }
            IntPtr after = owner == IntPtr.Zero ? IntPtr.Zero : PreviousVisible(owner, Handle, companion);
            if (belowCompanion && Native.IsWindowVisible(companion)) after = companion;
            IntPtr previous = PreviousVisible(Handle);
            if (previous == after) return false;
            // 仅在实际层级错误时重试旧请求，避免桌面辅助窗口引起反复重排。
            long now = Stopwatch.GetTimestamp();
            if (hasLayerRequest && requestedPredecessor == after)
            {
                bool wrongOrder = owner != IntPtr.Zero && !IsAbove(Handle, owner);
                if (Native.IsWindowVisible(companion))
                    wrongOrder |= belowCompanion ? !IsAbove(companion, Handle) : !IsAbove(Handle, companion);
                if (!wrongOrder || now - lastLayerRequest < Stopwatch.Frequency / 4) return false;
            }
            IntPtr requested = after;
            if (after != IntPtr.Zero && (Native.GetWindowLong(after, -20) & 8) != 0) after = new IntPtr(-2);
            if (!Native.SetWindowPos(Handle, after, 0, 0, 0, 0, 0x213)) return false;
            hasLayerRequest = true;
            requestedPredecessor = requested;
            lastLayerRequest = now;
            return true;
        }

        private static bool IsAbove(IntPtr upper, IntPtr lower)
        {
            for (IntPtr window = Native.GetWindow(lower, 3); window != IntPtr.Zero; window = Native.GetWindow(window, 3))
                if (window == upper) return true;
            return false;
        }

        // 不用隐藏的辅助 HWND 作为排序参照，避免系统窗口穿插时重复移动浮层。
        internal static IntPtr PreviousVisible(IntPtr window, IntPtr skip = default(IntPtr), IntPtr secondSkip = default(IntPtr))
        {
            for (IntPtr previous = Native.GetWindow(window, 3); previous != IntPtr.Zero; previous = Native.GetWindow(previous, 3))
                if (previous != skip && previous != secondSkip && Native.IsWindowVisible(previous)) return previous;
            return IntPtr.Zero;
        }

        // 恢复普通非置顶窗口的可见层级，保留窗口位置、大小和键盘焦点。
        public bool RaiseWithoutActivation()
        {
            return Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x213);
        }

        // 只移动自己的分层窗口，沿用已经上传的位图和层级。
        public void MovePresentation(Point position)
        {
            if (!Native.SetWindowPos(Handle, IntPtr.Zero, position.X, position.Y, 0, 0, 0x215))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }

        // 以指定物理屏幕坐标更新分层位图，不走 WinForms 的布局或 DPI 尺寸换算。
        public void SetBitmap(Bitmap bitmap, Point? location = null)
        {
            var position = location ?? Location;
            var destination = new Native.Point { X = position.X, Y = position.Y };
            IntPtr screen=Native.GetDC(IntPtr.Zero),memory=Native.CreateCompatibleDC(screen),image=bitmap.GetHbitmap(Color.FromArgb(0)),old=Native.SelectObject(memory,image);
            try
            {
                var size = new Native.Size { Width = bitmap.Width, Height = bitmap.Height };
                var source = new Native.Point();
                var blend = new Native.Blend { Operation = 0, Flags = 0, Alpha = 255, Format = 1 };
                if (!Native.UpdateLayeredWindow(Handle, screen, ref destination, ref size, memory, ref source, 0, ref blend, 2))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                HasBitmap = true;
            }
            finally { Native.SelectObject(memory,old); Native.DeleteObject(image); Native.DeleteDC(memory); Native.ReleaseDC(IntPtr.Zero,screen); }
        }
    }
    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] public struct Rect {public int Left,Top,Right,Bottom;}
        [StructLayout(LayoutKind.Sequential)] public struct Point {public int X,Y;}
        [StructLayout(LayoutKind.Sequential)] public struct Size {public int Width,Height;}
        [StructLayout(LayoutKind.Sequential,Pack=1)] public struct Blend {public byte Operation,Flags,Alpha,Format;}
        [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        public delegate bool EnumWindowsProc(IntPtr window,IntPtr parameter);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc callback,IntPtr parameter);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr window,uint command);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr window,uint flags);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window,out uint processId);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window,int command);
        [DllImport("user32.dll",SetLastError=true)] public static extern bool SetWindowPos(IntPtr window,IntPtr after,int x,int y,int width,int height,uint flags);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window,out Rect rect);
        [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr window,int attribute,out int value,int size);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr window,int attribute,out Rect value,int size);
        [DllImport("user32.dll",EntryPoint="SetWindowLongPtrW")] public static extern IntPtr SetWindowLongPtr(IntPtr window,int index,IntPtr value);
        [DllImport("user32.dll",EntryPoint="SetWindowLongW")] public static extern int SetWindowLong(IntPtr window,int index,int value);
        [DllImport("user32.dll",EntryPoint="GetWindowLongW")] public static extern int GetWindowLong(IntPtr window,int index);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr window,IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern uint GetPixel(IntPtr dc,int x,int y);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc,IntPtr value);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr value);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("user32.dll",SetLastError=true)] public static extern bool UpdateLayeredWindow(IntPtr window,IntPtr destination,ref Point position,ref Size size,IntPtr source,ref Point sourcePosition,int color,ref Blend blend,int flags);
    }
}
