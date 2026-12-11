using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

// 控制额度圆环与悬浮详情跟随 Codex 侧栏，或保持指定配色。
internal enum OverlayThemePreference { FollowCodex, Light, Dark }

// 外部吸附浮层：只操作自己的窗口，不修改客户端窗口或启动参数。
internal sealed class CodexRingOverlay : IDisposable
{
    private readonly System.Windows.Forms.Timer tracker=new System.Windows.Forms.Timer();
    private RingWindow floating=new RingWindow();
    private RingWindow details=new RingWindow();
    private IntPtr foreground, target;
    private int? five,week;
    private long? fiveReset,weekReset;
    private int? resetCards;
    private long? resetExpiry;
    private long?[] resetExpirations=new long?[0];
    private int lastDpi;
    private bool dirty=true, disposed, scanning, candidateScanning;
    private DateTime nextScan=DateTime.MinValue;
    private DateTime fastScanUntil=DateTime.MinValue;
    private Size geometrySize;
    private float geometryScale=1;
    private List<Rectangle> nativeControls=new List<Rectangle>();
    private Rectangle lastBounds;
    private DateTime retryIdentity=DateTime.MinValue,hoverStarted=DateTime.MinValue;
    private bool hovering,detailsDirty=true;
    private string snapshotNote;
    // 自动模式仅保留当前 Codex 窗口最近一次可信的亮暗判断。
    private bool? detectedDarkTheme;
    // 亮暗配色只在结果变化时触发圆环和详情重绘。
    private bool darkTheme;
    // 手动模式跳过采样，自动模式按采样间隔刷新。
    private OverlayThemePreference themePreference;
    private DateTime nextThemeSample = DateTime.MinValue;

    // 启动侧栏浮层并应用从托盘程序加载的主题偏好。
    public CodexRingOverlay(OverlayThemePreference preference){SetThemePreference(preference);tracker.Interval=100;tracker.Tick+=(sender,args)=>{try{Track();}catch{dirty=true;lastBounds=Rectangle.Empty;HideBoth();}};tracker.Start();}
    public void UpdateValues(int? fiveHour,int? weekly,long? fiveResetAt,long? weekResetAt,int? resetCardCount,long? resetCardExpiresAt,long?[] expirations,string note=null){if(snapshotNote!=note){snapshotNote=note;detailsDirty=true;}if(five!=fiveHour||week!=weekly){five=fiveHour;week=weekly;dirty=true;detailsDirty=true;}if(fiveReset!=fiveResetAt||weekReset!=weekResetAt||resetCards!=resetCardCount||resetExpiry!=resetCardExpiresAt||!resetExpirations.SequenceEqual(expirations)){fiveReset=fiveResetAt;weekReset=weekResetAt;resetCards=resetCardCount;resetExpiry=resetCardExpiresAt;resetExpirations=expirations;detailsDirty=true;}}
    private void HideBoth(){if(!floating.IsDisposed)floating.Hide();if(!details.IsDisposed)details.Hide();hovering=false;}

    // 失焦后保留已识别的客户端，浮层按其窗口层级排列，不因点击桌面而隐藏。
    private void Track()
    {
        if(disposed)return;
        if(floating.IsDisposed){floating=new RingWindow();dirty=true;lastBounds=Rectangle.Empty;}
        if(details.IsDisposed){details=new RingWindow();detailsDirty=true;}
        if(!floating.IsHandleCreated){dirty=true;lastBounds=Rectangle.Empty;}
        IntPtr active=Native.GetAncestor(Native.GetForegroundWindow(),3);
        if(target!=IntPtr.Zero&&!Native.IsWindow(target)){target=IntPtr.Zero;detectedDarkTheme=null;}
        if(active!=foreground||(DateTime.UtcNow>=retryIdentity&&(target==IntPtr.Zero||active!=target)))
        {
            if(target==IntPtr.Zero||(active!=target&&IsCodexWindow(active)))FindMainWindow(active,target==IntPtr.Zero);
            foreground=active;retryIdentity=DateTime.UtcNow.AddSeconds(target==IntPtr.Zero?1:4);
        }
        Native.Rect nativeRect;Native.Point origin=new Native.Point();
        if(target==IntPtr.Zero||!Native.IsWindowVisible(target)||Native.IsIconic(target)||!Native.GetClientRect(target,out nativeRect)||!Native.ClientToScreen(target,ref origin))
        {HideBoth();return;}
        int cloaked=0;Native.DwmGetWindowAttribute(target,14,out cloaked,4);if(cloaked!=0){HideBoth();return;}
        int dpi=(int)Native.GetDpiForWindow(target);if(dpi<=0)dpi=96;float scale=dpi/96f;
        Rectangle client=new Rectangle(origin.X,origin.Y,nativeRect.Right,nativeRect.Bottom);
        if(client.Size!=geometrySize||geometryScale!=scale){
            // 尺寸变化时先按底部锚点投影，避免旧坐标被丢弃后跳到保守回退位置。
            if(!geometrySize.IsEmpty&&nativeControls.Count>0)nativeControls=ProjectControls(nativeControls,geometrySize,client.Size,geometryScale,scale);
            geometrySize=client.Size;geometryScale=scale;nextScan=DateTime.MinValue;fastScanUntil=DateTime.UtcNow.AddSeconds(1);
            details.Hide();hovering=false;
        }
        if(DateTime.UtcNow>=nextScan&&!scanning)ScanNativeControls(target,client,scale);
        Size size=new Size((int)Math.Ceiling(34*scale),(int)Math.Ceiling(133*scale));
        Rectangle bounds=Place(client,nativeControls,size,scale);
        if(bounds.Top<client.Top+(int)(60*scale)){HideBoth();return;}
        TrackTheme(client,bounds,scale);
        if(lastDpi!=dpi||dirty){using(var bitmap=Render(five,week,dpi,darkTheme))floating.SetBitmap(bitmap);lastDpi=dpi;dirty=false;}
        floating.Attach(target);
        if(bounds!=lastBounds){floating.Bounds=bounds;lastBounds=bounds;}
        if(!floating.Visible)floating.Show();
        floating.EnsureVisible(details.Handle);
        TrackHover(bounds,dpi);
    }

    // 手动选择立即更新配色；回到自动时，下个跟踪周期重新识别。
    public void SetThemePreference(OverlayThemePreference preference)
    {
        themePreference = preference;
        nextThemeSample = DateTime.MinValue;
        if (preference != OverlayThemePreference.FollowCodex) ApplyTheme(preference == OverlayThemePreference.Dark);
    }

    // 让圆环和悬浮详情使用同一主题，下一次绘制时同步刷新。
    private void ApplyTheme(bool useDarkTheme)
    {
        if (darkTheme == useDarkTheme) return;
        darkTheme = useDarkTheme;
        dirty = true;
        detailsDirty = true;
    }

    // 约每秒查看一次可见侧栏。受遮挡时沿用该窗口上次成功识别的主题。
    private void TrackTheme(Rectangle client, Rectangle bounds, float scale)
    {
        if (themePreference != OverlayThemePreference.FollowCodex || DateTime.UtcNow < nextThemeSample) return;
        nextThemeSample = DateTime.UtcNow.AddSeconds(1);
        bool? sampled = SampleSidebarTheme(target, client, bounds, scale,
            floating.Visible ? floating.Bounds : Rectangle.Empty, details.Visible ? details.Bounds : Rectangle.Empty);
        if (sampled.HasValue) detectedDarkTheme = sampled;
        ApplyTheme(detectedDarkTheme ?? IsWindowsAppThemeDark());
    }

    // 侧栏尚未成功识别时，用 Windows 的应用主题作为初始配色。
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

    // 只取圆环两侧留白的少量颜色值，跳过本程序浮层和其他窗口遮住的位置。
    private static bool? SampleSidebarTheme(IntPtr owner, Rectangle client, Rectangle bounds, float scale,
        Rectangle currentRing, Rectangle currentDetails)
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
                    if (!client.Contains(point) || currentRing.Contains(point) || currentDetails.Contains(point)) continue;
                    var hit = Native.WindowFromPoint(new Native.Point { X = point.X, Y = point.Y });
                    if (Native.GetAncestor(hit, 2) != owner) continue;
                    uint color = Native.GetPixel(dc, point.X, point.Y);
                    if (color != UInt32.MaxValue) colors.Add(Color.FromArgb((int)(color & 255), (int)((color >> 8) & 255), (int)((color >> 16) & 255)));
                }
            }
            return ClassifySidebarTheme(colors);
        }
        finally { Native.ReleaseDC(IntPtr.Zero, dc); }
    }

    // 至少三个有效样本且其中三分之二亮暗一致，避免按钮和中间色导致误判。
    private static bool? ClassifySidebarTheme(ICollection<Color> colors)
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
    // 验证真实侧栏或标准可调整大小的主窗口，不能仅凭同一进程将宠物识别成主窗口。
    private static bool LooksLikeMainSidebar(IEnumerable<Rectangle> controls,int clientHeight,float scale)
    {
        var buttons=controls.ToList();return buttons.Count>=2&&buttons.Max(r=>r.Top)-buttons.Min(r=>r.Top)>=Math.Min(60*scale,clientHeight*0.2f);
    }
    private static bool IsConventionalMainWindow(bool processMain,int style,int extra)
    {return processMain&&(style&0x40000)!=0&&(extra&(0x80|0x80000))==0;}
    private static bool HasMainWindowSidebar(IntPtr handle)
    {
        Native.Rect rect;var origin=new Native.Point();
        if(!Native.IsWindowVisible(handle)||Native.IsIconic(handle)||!Native.GetClientRect(handle,out rect)||!Native.ClientToScreen(handle,ref origin))return false;
        int dpi=(int)Native.GetDpiForWindow(handle);float scale=(dpi>0?dpi:96)/96f;
        try{if(LooksLikeMainSidebar(ReadSidebarControls(handle,new Rectangle(origin.X,origin.Y,rect.Right,rect.Bottom),scale),rect.Bottom,scale))return true;}catch{}
        // 无障碍树暂时不可用时，只接受系统识别的可调整大小主窗口，排除透明/工具窗口。
        try{uint pid;Native.GetWindowThreadProcessId(handle,out pid);using(var process=Process.GetProcessById((int)pid)){
            int style=Native.GetWindowLong(handle,-16),extra=Native.GetWindowLong(handle,-20);
            return IsConventionalMainWindow(process.MainWindowHandle==handle,style,extra);
        }}catch{return false;}
    }
    // 背景线程检查候选窗口；暂时无法确认时保留原目标，主窗口关闭后枚举同进程窗口重新发现。
    private void FindMainWindow(IntPtr active,bool discover)
    {
        if(candidateScanning)return;candidateScanning=true;
        Task.Run(()=>{
            IntPtr found=IntPtr.Zero;
            try{
                if(IsCodexWindow(active)&&HasMainWindowSidebar(active))found=active;
                if(found==IntPtr.Zero&&discover)Native.EnumWindows((handle,unused)=>{
                    if(IsCodexWindow(handle)&&HasMainWindowSidebar(handle)){found=handle;return false;}return true;
                },IntPtr.Zero);
            }catch{}
            try{floating.BeginInvoke(new Action(()=>{
                candidateScanning=false;if(disposed||found==IntPtr.Zero||!Native.IsWindow(found))return;
                if(target!=IntPtr.Zero&&target!=found&&Native.GetAncestor(Native.GetForegroundWindow(),3)!=found)return;
                if(target!=found){target=found;detectedDarkTheme=null;nextThemeSample=DateTime.MinValue;nativeControls.Clear();geometrySize=Size.Empty;nextScan=DateTime.MinValue;details.Hide();hovering=false;lastBounds=Rectangle.Empty;}
                Track();
            }));}catch{candidateScanning=false;}
        });
    }
    // 查询左侧栏按钮的屏幕几何，不读取任何按钮名称或会话文本。
    private static List<Rectangle> ReadSidebarControls(IntPtr handle,Rectangle client,float scale)
    {
        var result=new List<Rectangle>();var root=AutomationElement.FromHandle(handle);
        var buttons=root.FindAll(TreeScope.Descendants,new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Button),new PropertyCondition(AutomationElement.IsOffscreenProperty,false)));
        foreach(AutomationElement element in buttons){var r=element.Current.BoundingRectangle;
            if(!r.IsEmpty&&r.Width>=8*scale&&r.Height>=8*scale&&r.Height<=72*scale&&r.Top>=client.Top&&r.Bottom<=client.Bottom+2&&r.Left>=client.Left-2&&r.Right<=client.Left+58*scale)
                result.Add(new Rectangle((int)Math.Floor(r.Left-client.Left),(int)Math.Floor(r.Top-client.Top),(int)Math.Ceiling(r.Width),(int)Math.Ceiling(r.Height)));}
        return result;
    }

    // 仅查询原生按钮几何，不读取名称、文本、聊天或账户；单个后台查询避免阻塞界面。
    private void ScanNativeControls(IntPtr handle,Rectangle client,float scale)
    {
        scanning=true;nextScan=DateTime.UtcNow.AddMilliseconds(DateTime.UtcNow<fastScanUntil?120:4000);
        Task.Run(()=>{
            var result=new List<Rectangle>();try{result=ReadSidebarControls(handle,client,scale);}catch{}
            // 空/异常快照不覆盖已确认的按钮几何，避免提供程序短暂失效引起跳动。
            try{floating.BeginInvoke(new Action(()=>{
                scanning=false;if(target!=handle)return;
                Native.Rect current;var point=new Native.Point();
                if(!Native.GetClientRect(handle,out current)||!Native.ClientToScreen(handle,ref point))return;
                if(point.X!=client.X||point.Y!=client.Y||current.Right!=client.Width||current.Bottom!=client.Height){nextScan=DateTime.MinValue;return;}
                // 最大化动画中可能先返回旧页坐标；保留已投影到新底边的按钮，直到读到新底部锚点。
                bool hasCachedFooter=nativeControls.Any(r=>r.Top>client.Height/2&&client.Height-r.Bottom<=80*scale);
                bool hasFreshFooter=result.Any(r=>r.Top>client.Height/2&&client.Height-r.Bottom<=80*scale);
                if(result.Count>0&&(!hasCachedFooter||hasFreshFooter)){nativeControls=result;geometrySize=client.Size;geometryScale=scale;}
                if(!disposed)Track();
            }));}
            catch { scanning=false; }
        });
    }

    // 顶部按钮保持顶部锚定，连续的底部按钮保持距窗口底边的距离；支持跨 DPI 切换。
    internal static List<Rectangle> ProjectControls(IEnumerable<Rectangle> controls,Size before,Size after,float beforeScale,float afterScale)
    {
        var items=controls.ToList();var bottom=new HashSet<Rectangle>();
        var ordered=items.Where(r=>r.Top>before.Height/2).OrderByDescending(r=>r.Bottom).ToList();
        if(ordered.Count>0&&before.Height-ordered[0].Bottom<=80*beforeScale){
            int top=ordered[0].Top;bottom.Add(ordered[0]);
            foreach(var rectangle in ordered.Skip(1)){if(top-rectangle.Bottom>20*beforeScale)break;bottom.Add(rectangle);top=Math.Min(top,rectangle.Top);}
        }
        float ratio=afterScale/beforeScale;float heightChange=after.Height-before.Height*ratio;
        return items.Select(r=>new Rectangle((int)Math.Round(r.X*ratio),(int)Math.Round(r.Y*ratio+(bottom.Contains(r)?heightChange:0)),(int)Math.Round(r.Width*ratio),(int)Math.Round(r.Height*ratio))).ToList();
    }

    // 始终在窗口内部左栏；紧贴实际原生底部按钮，不再回退到窗口外侧。
    internal static Rectangle Place(Rectangle client,IEnumerable<Rectangle> controls,Size size,float scale)
    {
        int gap=Math.Max(3,(int)Math.Round(4*scale));int left=client.Left+(int)Math.Round((52*scale-size.Width)/2);
        var local=controls.Where(r=>r.Width>=8*scale&&r.Height>=8*scale&&r.Height<=72*scale&&r.Top>=0&&r.Bottom<=client.Height+2).ToList();
        int anchor=client.Height-(int)Math.Round(44*scale);
        var lower=local.Where(r=>r.Top>client.Height/2&&r.Bottom<=client.Height+2).OrderByDescending(r=>r.Bottom).ToList();
        if(lower.Count>0){anchor=lower[0].Top;foreach(var r in lower.Skip(1)){if(anchor-r.Bottom<=20*scale)anchor=Math.Min(anchor,r.Top);else break;}}
        else anchor-=(int)Math.Round(88*scale);
        int top=anchor-size.Height-gap;
        for(int attempt=0;attempt<=local.Count;attempt++){
            var collisions=local.Where(r=>r.Left<left-client.Left+size.Width+gap&&r.Right>left-client.Left-gap&&r.Top<top+size.Height+gap&&r.Bottom>top-gap).ToList();
            if(collisions.Count==0)break;top=collisions.Min(r=>r.Top)-size.Height-gap;}
        return new Rectangle(left,client.Top+top,size.Width,size.Height);
    }

    // 浮层鼠标穿透，因此通过屏幕坐标检测悬浮，不拦截客户端点击。
    private void TrackHover(Rectangle bounds,int dpi)
    {
        Point cursor=Cursor.Position;
        // 圆环被其他窗口盖住时，不为其显示穿出遮挡窗口的悬浮卡片。
        if(Native.GetAncestor(Native.WindowFromPoint(new Native.Point {X=cursor.X,Y=cursor.Y}),3)!=target){details.Hide();hovering=false;return;}
        if(!bounds.Contains(cursor)&&(!details.Visible||!details.Bounds.Contains(cursor))){details.Hide();hovering=false;return;}
        if(!hovering){hovering=true;hoverStarted=DateTime.UtcNow;}
        if((DateTime.UtcNow-hoverStarted).TotalMilliseconds<300)return;
        if(!details.IsHandleCreated)detailsDirty=true;
        if(detailsDirty||details.Width!=(int)Math.Ceiling(236*dpi/96f)){using(var bitmap=RenderDetails(five,week,fiveReset,weekReset,resetCards,resetExpiry,resetExpirations,dpi,snapshotNote,darkTheme))details.SetBitmap(bitmap);detailsDirty=false;}
        Rectangle work=Screen.FromRectangle(bounds).WorkingArea;
        details.Bounds=DetailBounds(bounds,details.Size,work,Math.Max(4,(int)(8*dpi/96f)));
        details.Attach(target);if(!details.Visible)details.Show();details.EnsureVisible(floating.Handle);
    }
    internal static Rectangle DetailBounds(Rectangle card,Size size,Rectangle work,int gap)
    {int x=card.Right+gap;if(x+size.Width>work.Right)x=card.Left-size.Width-gap;return new Rectangle(Math.Max(work.Left,Math.Min(x,work.Right-size.Width)),Math.Max(work.Top,Math.Min(card.Top+(card.Height-size.Height)/2,work.Bottom-size.Height)),size.Width,size.Height);}
    private static string ResetText(long? timestamp){try{return timestamp.HasValue?DateTimeOffset.FromUnixTimeSeconds(timestamp.Value).ToLocalTime().ToString("MM/dd HH:mm")+" 重置":"重置时间暂不可用";}catch{return "重置时间暂不可用";}}
    private static string ExpiryText(long? timestamp){try{return timestamp.HasValue?"最近到期："+DateTimeOffset.FromUnixTimeSeconds(timestamp.Value).ToLocalTime().ToString("MM/dd HH:mm"):"到期时间暂不可用";}catch{return "到期时间暂不可用";}}

    // 集中维护圆环和详情的表面、文字及状态色，额度渐变沿用现有节点。
    private sealed class OverlayPalette
    {
        public Color RingBackground, RingBorder, DetailsBackground, DetailsBorder;
        public Color Text, SecondaryText, WarningText, FiveHourText, WeeklyText;
        public Color Divider, Track, EmptyTrack;
    }

    private static readonly OverlayPalette LightPalette = new OverlayPalette
    {
        RingBackground = Color.FromArgb(238,247,250,251),
        RingBorder = Color.FromArgb(35,82,100,116),
        DetailsBackground = Color.FromArgb(252,255,255,255),
        DetailsBorder = Color.FromArgb(215,224,231),
        Text = Color.FromArgb(37,49,58),
        SecondaryText = Color.FromArgb(83,97,107),
        WarningText = Color.FromArgb(137,86,29),
        FiveHourText = Color.FromArgb(17,111,166),
        WeeklyText = Color.FromArgb(8,120,88),
        Divider = Color.FromArgb(224,231,236),
        Track = Color.FromArgb(219,229,233),
        EmptyTrack = Color.FromArgb(238,181,186)
    };

    private static readonly OverlayPalette DarkPalette = new OverlayPalette
    {
        RingBackground = Color.FromArgb(232,39,39,39),
        RingBorder = Color.FromArgb(160,65,65,65),
        DetailsBackground = Color.FromArgb(252,37,37,37),
        DetailsBorder = Color.FromArgb(91,91,91),
        Text = Color.FromArgb(244,244,244),
        SecondaryText = Color.FromArgb(195,198,202),
        WarningText = Color.FromArgb(245,186,111),
        FiveHourText = Color.FromArgb(105,182,245),
        WeeklyText = Color.FromArgb(103,218,165),
        Divider = Color.FromArgb(74,74,74),
        Track = Color.FromArgb(68,68,68),
        EmptyTrack = Color.FromArgb(213,100,110)
    };

    // 以当前主题绘制额度、重置时间及可用重置卡详情。
    internal static Bitmap RenderDetails(int? five,int? week,long? fiveAt,long? weekAt,int? cards,long? expiry,long?[] expirations,int dpi,string note=null,bool useDarkTheme=false)
    {
        var palette = useDarkTheme ? DarkPalette : LightPalette;
        int lines=cards>0?Math.Max(1,expirations.Length)+(cards>expirations.Length&&expirations.Length>0?1:0):0;
        float scale=dpi/96f;int height=178+lines*17;var bitmap=new Bitmap((int)Math.Ceiling(236*scale),(int)Math.Ceiling(height*scale),PixelFormat.Format32bppPArgb);
        using(var g=Graphics.FromImage(bitmap)){
            g.Clear(Color.Transparent);g.ScaleTransform(scale,scale);g.SmoothingMode=SmoothingMode.AntiAlias;g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using(var shape=Round(new RectangleF(1,1,233,height-3),12)){using(var background=new SolidBrush(palette.DetailsBackground))g.FillPath(background,shape);using(var border=new Pen(palette.DetailsBorder,1))g.DrawPath(border,shape);}
            DrawText(g,"Codex 剩余额度",16,13,12,palette.Text,true);
            if(note!=null)DrawText(g,note,16,31,8,palette.WarningText,false);
            DrawText(g,"5 小时额度",16,45,10,palette.SecondaryText,false);
            DrawText(g,five.HasValue?five+"%":"—",174,41,18,palette.FiveHourText,true);
            DrawText(g,ResetText(fiveAt),16,66,9,palette.SecondaryText,false);
            using(var pen=new Pen(palette.Divider))g.DrawLine(pen,16,88,220,88);
            DrawText(g,"每周额度",16,99,10,palette.SecondaryText,false);
            DrawText(g,week.HasValue?week+"%":"—",174,95,18,palette.WeeklyText,true);
            DrawText(g,ResetText(weekAt),16,122,9,palette.SecondaryText,false);
            using(var pen=new Pen(palette.Divider))g.DrawLine(pen,16,143,220,143);
            DrawText(g,cards>0?"可用重置卡："+cards.Value+" 张":cards==0?"暂无可用重置卡":"重置卡信息暂不可用",16,153,9,palette.SecondaryText,false);
            if(cards>0){
                for(int index=0;index<expirations.Length;index++)DrawText(g,"第 "+(index+1)+" 张："+ExpiryText(expirations[index]).Replace("最近到期：","")+ (expirations[index].HasValue?" 到期":""),16,172+index*17,8.5f,palette.SecondaryText,false);
                if(expirations.Length==0)DrawText(g,"到期信息暂不可用",16,172,8.5f,palette.SecondaryText,false);
                else if(cards>expirations.Length)DrawText(g,"其余 "+(cards.Value-expirations.Length)+" 张到期信息未返回",16,172+expirations.Length*17,8.5f,palette.SecondaryText,false);
            }
        }return bitmap;
    }
    private static void DrawText(Graphics g,string text,float x,float y,float size,Color color,bool bold)
    {using(var font=new Font("Microsoft YaHei UI",size,bold?FontStyle.Bold:FontStyle.Regular,GraphicsUnit.Pixel))using(var brush=new SolidBrush(color))g.DrawString(text,font,brush,x,y);}

    // 保留原来上下两个独立圆环、百分数和 5h/周额度标签，按实际 DPI 绘制透明像素。
    internal static Bitmap Render(int? five,int? week,int dpi,bool useDarkTheme=false)
    {
        var palette = useDarkTheme ? DarkPalette : LightPalette;
        float scale=dpi/96f;var bitmap=new Bitmap((int)Math.Ceiling(34*scale),(int)Math.Ceiling(133*scale),PixelFormat.Format32bppPArgb);
        using(var g=Graphics.FromImage(bitmap)){
            g.Clear(Color.Transparent);g.ScaleTransform(scale,scale);g.SmoothingMode=SmoothingMode.AntiAlias;g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using(var path=Round(new RectangleF(0.5f,0.5f,33,132),10)){
                using(var background=new SolidBrush(palette.RingBackground))g.FillPath(background,path);
                using(var border=new Pen(palette.RingBorder,0.8f))g.DrawPath(border,path);}
            Meter(g,7,five,"5h额度",palette);Meter(g,70,week,"周额度",palette);
        }return bitmap;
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
    // 用主题色绘制轨道和标签，通过既有渐变与数值共同表达剩余额度。
    private static void Meter(Graphics g,int top,int? value,string label,OverlayPalette palette)
    {
        Color color=value.HasValue?MeterColor(value.Value):Color.FromArgb(144,158,168);
        using(var track=new Pen(value==0?palette.EmptyTrack:palette.Track,3.3f))g.DrawEllipse(track,5,top,24,24);
        if(value.HasValue&&value.Value>0)using(var pen=new Pen(color,3.3f)){pen.StartCap=LineCap.Round;pen.EndCap=LineCap.Round;g.DrawArc(pen,5,top,24,24,-90,Math.Min(100,Math.Max(0,value.Value))*3.6f);}
        using(var alignment=new StringFormat {Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center}){
            using(var font=new Font("Microsoft YaHei UI",11,FontStyle.Bold,GraphicsUnit.Pixel))using(var brush=new SolidBrush(palette.Text))g.DrawString(value.HasValue?value.Value+"%":"—",font,brush,new RectangleF(0,top+29,34,15),alignment);
            using(var font=new Font("Microsoft YaHei UI",7.5f,FontStyle.Regular,GraphicsUnit.Pixel))using(var brush=new SolidBrush(palette.SecondaryText))g.DrawString(label,font,brush,new RectangleF(0,top+44,34,11),alignment);
        }
    }
    private static GraphicsPath Round(RectangleF r,float radius){var p=new GraphicsPath();float d=radius*2;p.AddArc(r.Left,r.Top,d,d,180,90);p.AddArc(r.Right-d,r.Top,d,d,270,90);p.AddArc(r.Right-d,r.Bottom-d,d,d,0,90);p.AddArc(r.Left,r.Bottom-d,d,d,90,90);p.CloseFigure();return p;}
    public void Dispose(){disposed=true;tracker.Stop();tracker.Dispose();floating.Dispose();details.Dispose();}

    // 自检仅创建自己的分层测试窗口，不访问或修改真实客户端。
    internal static void SelfTest(string directory)
    {
        System.IO.Directory.CreateDirectory(directory);
        TestThemes(directory);
        // 宠物同进程且含一排按钮：不能替换有纵向导航栏的客户端窗口。
        var mainSidebar=new[]{new Rectangle(8,20,36,36),new Rectangle(8,110,36,36)};
        var petButtons=new[]{new Rectangle(4,30,20,20),new Rectangle(28,30,20,20)};
        if(!LooksLikeMainSidebar(mainSidebar,250,1)||LooksLikeMainSidebar(petButtons,250,1)||LooksLikeMainSidebar(new Rectangle[0],700,1))throw new Exception("主窗口与宠物侧栏识别");
        if(!IsConventionalMainWindow(true,0x40000,0)||IsConventionalMainWindow(false,0x40000,0)||IsConventionalMainWindow(true,0,0)||IsConventionalMainWindow(true,0x40000,0x80000)||IsConventionalMainWindow(true,0x40000,0x80))throw new Exception("标准主窗口与透明宠物窗口识别");
        // 验证固定端点、蓝色区间和渐变中间值，避免阈值退化为跳色。
        if(MeterColor(0)!=Color.FromArgb(220,53,65)||MeterColor(10)!=Color.FromArgb(220,53,65)||MeterColor(50)!=Color.FromArgb(42,119,215)||MeterColor(60)!=Color.FromArgb(52,153,222)||MeterColor(80)!=Color.FromArgb(38,176,219)||MeterColor(90)!=Color.FromArgb(34,197,125)||MeterColor(100)!=Color.FromArgb(34,197,125)||MeterColor(55)!=Color.FromArgb(47,136,219))throw new Exception("额度渐变颜色边界");
        using(var bitmap=Render(57,93,144)){
            if(bitmap.Width!=51||bitmap.Height!=200)throw new Exception("DPI尺寸");
            bitmap.Save(System.IO.Path.Combine(directory,"overlay-style.png"));
            using(var window=new RingWindow()){
                int style=Native.GetWindowLong(window.Handle,-20);
                int expected=0x80000|0x20|0x80|0x08000000;
                if((style&expected)!=expected)throw new Exception("分层/鼠标穿透/不激活样式");
                window.SetBitmap(bitmap);
            }
        }
        var client=new Rectangle(0,0,800,700);
        var controls=new[]{new Rectangle(8,660,36,36),new Rectangle(8,616,36,36),new Rectangle(8,572,36,36)};
        Rectangle position=Place(client,controls,new Size(34,133),1);
        if(position.Bottom!=568)throw new Exception("原生更新按钮避让");
        Rectangle moved=Place(new Rectangle(150,100,800,700),controls,new Size(34,133),1);
        if(moved.X-position.X!=150||moved.Y-position.Y!=100)throw new Exception("窗口移动跟随");
        var maximized=ProjectControls(controls,new Size(800,700),new Size(1200,1000),1,1);
        var maximizedPosition=Place(new Rectangle(0,0,1200,1000),maximized,new Size(34,133),1);
        if(maximizedPosition.Bottom-position.Bottom!=300)throw new Exception("最大化首帧底部锚定");
        if(!ProjectControls(maximized,new Size(1200,1000),new Size(800,700),1,1).SequenceEqual(controls))throw new Exception("还原首帧底部锚定");
        var scaled=ProjectControls(controls,new Size(800,700),new Size(1200,1050),1,1.5f);
        var scaledPosition=Place(new Rectangle(0,0,1200,1050),scaled,new Size(51,200),1.5f);
        if(scaledPosition.Bottom!=(int)(position.Bottom*1.5))throw new Exception("跨DPI切换底部锚定");
        var withTop=controls.Concat(new[]{new Rectangle(8,60,36,36),new Rectangle(8,400,36,36)}).ToList();
        var withTopProjected=ProjectControls(withTop,new Size(800,700),new Size(1200,1000),1,1);
        if(withTopProjected[3].Top!=60||withTopProjected[4].Top!=400)throw new Exception("顶部按钮不能随底部平移");
        foreach(int dpi in new[]{96,120,144}){
            float scale=dpi/96f;var frame=new Rectangle(400,150,1000,900);var size=new Size((int)Math.Ceiling(34*scale),(int)Math.Ceiling(133*scale));
            Rectangle fallback=Place(frame,new Rectangle[0],size,scale);
            if(fallback.Left<frame.Left||fallback.Right>frame.Left+60*scale||fallback.Bottom>frame.Bottom)throw new Exception("窗口内回退");
        }
        var withoutUpdate=Place(client,new[]{new Rectangle(8,660,36,36)},new Size(34,133),1);
        if(withoutUpdate.Bottom!=656)throw new Exception("紧贴头像");
        var originalQuota=Place(client,new[]{new Rectangle(8,660,36,36),new Rectangle(8,616,36,36)},new Size(34,133),1);
        if(originalQuota.Bottom-position.Bottom!=44)throw new Exception("新增更新按钮必须按实际高度与间距上移");
        var updateGone=Place(client,new[]{new Rectangle(8,660,36,36),new Rectangle(8,616,36,36)},new Size(34,133),1);
        if(updateGone!=originalQuota)throw new Exception("更新按钮消失必须恢复位置");
        var huge=Place(client,new[]{new Rectangle(8,0,36,700)},new Size(34,133),1);
        if(huge.Top<client.Top)throw new Exception("无效几何导致闪隐");
        var tooltipBounds=DetailBounds(new Rectangle(900,600,34,133),new Size(236,156),new Rectangle(0,0,1024,768),8);
        if(tooltipBounds.Right>1024||tooltipBounds.Bottom>768||tooltipBounds.Left<0)throw new Exception("悬浮提示越界");
        using(var tooltip=RenderDetails(79,86,1793870400,1794460800,2,1795070400,new long?[]{1795070400,1795156800},144)){
            if(tooltip.Height!=(178+2*17)*1.5)throw new Exception("多张重置卡逐行展示");
            tooltip.Save(System.IO.Path.Combine(directory,"hover-style.png"));
            using(var window=new RingWindow()){
                window.SetBitmap(tooltip);window.Location=new Point(-32000,-32000);window.EnsureVisible();window.Hide();window.EnsureVisible();
                if(!Native.IsWindowVisible(window.Handle))throw new Exception("原生可见性恢复");
            }
        }
        using(var noCards=RenderDetails(null,null,null,null,0,null,new long?[0],144))if(noCards.Height!=267)throw new Exception("无卡提示收起到期信息");
        // 用自有的离屏窗口模拟客户端、圆环和遮挡应用，验证失焦后的真实原生层级。
        IntPtr foregroundBefore=Native.GetForegroundWindow();
        using(var owner=new RingWindow())using(var ring=new RingWindow())using(var popup=new RingWindow())using(var cover=new RingWindow())using(var image=Render(50,80,96)) {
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
        System.IO.File.WriteAllText(System.IO.Path.Combine(directory,"overlay-test.txt"),"PASS: theme detection, light/dark rendering, layered/click-through/no-activate, DPI/geometry/hover, visibility restoration, owner attachment, Z order, foreground unchanged. Only synthetic windows; no Codex interaction.");
    }

    // 用受控样本检查亮暗判断、遮挡回退和两种配色在不同 DPI 下的位图输出。
    private static void TestThemes(string directory)
    {
        var dark = Color.FromArgb(25,27,28);
        var light = Color.FromArgb(245,246,247);
        if (ClassifySidebarTheme(new[]{dark,dark,dark,dark,light,light}) != true ||
            ClassifySidebarTheme(new[]{light,light,light,light,dark,dark}) != false ||
            ClassifySidebarTheme(new[]{dark,dark,light,light,Color.Gray}) != null ||
            ClassifySidebarTheme(new[]{dark,dark}) != null ||
            ClassifySidebarTheme(new Color[0]) != null)
            throw new Exception("侧栏主题采样判定");

        foreach (int dpi in new[]{96,120,144})
        {
            using(var ringLight = Render(92,66,dpi))
            using(var ringDark = Render(92,66,dpi,true))
            using(var detailsLight = RenderDetails(92,66,null,null,0,null,new long?[0],dpi,"更新延迟"))
            using(var detailsDark = RenderDetails(92,66,null,null,0,null,new long?[0],dpi,"更新延迟",true))
            {
                if (ringLight.Size != ringDark.Size || detailsLight.Size != detailsDark.Size ||
                    ringLight.GetPixel(ringLight.Width/2,ringLight.Height/2).R < 220 ||
                    ringDark.GetPixel(ringDark.Width/2,ringDark.Height/2).R > 60 ||
                    detailsLight.GetPixel(detailsLight.Width/2,detailsLight.Height-12).R < 220 ||
                    detailsDark.GetPixel(detailsDark.Width/2,detailsDark.Height-12).R > 60 ||
                    ringDark.GetPixel(0,0).A != 0 || detailsDark.GetPixel(0,0).A != 0)
                    throw new Exception("主题切换应更新圆环和详情配色并保留布局及透明边角");
                if (dpi == 144)
                {
                    ringDark.Save(System.IO.Path.Combine(directory,"overlay-dark.png"));
                    detailsDark.Save(System.IO.Path.Combine(directory,"hover-dark.png"));
                }
            }
        }
    }

    // 原生分层工具窗口：不激活、不进任务栏、鼠标穿透，不设置系统级 TopMost。
    private sealed class RingWindow : Form
    {
        private IntPtr owner;
        public RingWindow(){AutoScaleMode=AutoScaleMode.None;FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;StartPosition=FormStartPosition.Manual;var handle=Handle;}
        protected override bool ShowWithoutActivation {get{return true;}}
        protected override CreateParams CreateParams {get{var p=base.CreateParams;p.ExStyle|=0x80000|0x20|0x80|0x08000000;return p;}}
        public void Attach(IntPtr target){if(owner==target)return;if(IntPtr.Size==8)Native.SetWindowLongPtr(Handle,-8,target);else Native.SetWindowLong(Handle,-8,target.ToInt32());owner=target;}
        // companion 是另一张浮层；插入到 owner 正上方，保留其他应用的遮挡关系。
        public void EnsureVisible(IntPtr companion=default(IntPtr))
        {
            if(!Native.IsWindowVisible(Handle))Native.ShowWindow(Handle,4);
            IntPtr after=owner==IntPtr.Zero?IntPtr.Zero:Native.GetWindow(owner,3);
            for(int i=0;i<2&&after!=IntPtr.Zero&&(after==Handle||after==companion);i++)after=Native.GetWindow(after,3);
            // 避免借用系统置顶窗口的层级将本浮层意外变成 TopMost。
            if(after!=IntPtr.Zero&&(Native.GetWindowLong(after,-20)&8)!=0)after=new IntPtr(-2);
            Native.SetWindowPos(Handle,after,0,0,0,0,0x213);
        }
        public void SetBitmap(Bitmap bitmap)
        {
            IntPtr screen=Native.GetDC(IntPtr.Zero),memory=Native.CreateCompatibleDC(screen),image=bitmap.GetHbitmap(Color.FromArgb(0)),old=Native.SelectObject(memory,image);
            try{var size=new Native.Size {Width=bitmap.Width,Height=bitmap.Height};var source=new Native.Point();var blend=new Native.Blend {Operation=0,Flags=0,Alpha=255,Format=1};if(!Native.UpdateLayeredWindow(Handle,screen,IntPtr.Zero,ref size,memory,ref source,0,ref blend,2))throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());}
            finally{Native.SelectObject(memory,old);Native.DeleteObject(image);Native.DeleteDC(memory);Native.ReleaseDC(IntPtr.Zero,screen);}
        }
    }
    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] public struct Rect {public int Left,Top,Right,Bottom;}
        [StructLayout(LayoutKind.Sequential)] public struct Point {public int X,Y;}
        [StructLayout(LayoutKind.Sequential)] public struct Size {public int Width,Height;}
        [StructLayout(LayoutKind.Sequential,Pack=1)] public struct Blend {public byte Operation,Flags,Alpha,Format;}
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
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window,IntPtr after,int x,int y,int width,int height,uint flags);
        [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr window,out Rect rect);
        [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr window,ref Point point);
        [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr window,int attribute,out int value,int size);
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
        [DllImport("user32.dll",SetLastError=true)] public static extern bool UpdateLayeredWindow(IntPtr window,IntPtr destination,IntPtr position,ref Size size,IntPtr source,ref Point sourcePosition,int color,ref Blend blend,int flags);
    }
}
