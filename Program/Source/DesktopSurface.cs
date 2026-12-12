using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace DesktopScenes
{
    // All entry points in this manager are invoked on the host's WinForms UI thread.
    // It is an add-on desktop surface: it never replaces Explorer.exe; taskbar auto-hide is delegated to the host.
    public sealed class DesktopSurfaceManager : IDisposable
    {
        readonly Func<string, DesktopMonitorPrefs> readPrefs;
        readonly Action<string, DesktopMonitorPrefs> savePrefs;
        readonly Func<string, bool> invoke;
        readonly Action<string> openPanel;
        readonly Action<string> chooseWallpaper;
        readonly Action chooseHapp;
        readonly Dictionary<string, DockWindow> docks = new Dictionary<string, DockWindow>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, SurfaceDialog> launchers = new Dictionary<string, SurfaceDialog>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, SurfaceDialog> explorers = new Dictionary<string, SurfaceDialog>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, SurfaceDialog> settings = new Dictionary<string, SurfaceDialog>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, SurfaceDialog> quickPanels = new Dictionary<string, SurfaceDialog>(StringComparer.OrdinalIgnoreCase);
        SystemStatus latest;
        bool disposed;

        public DesktopSurfaceManager(Func<string, DesktopMonitorPrefs> prefs,
            Action<string, DesktopMonitorPrefs> save, Func<string, bool> action,
            Action<string> panel, Action<string> wallpaper, Action chooseHapp)
        {
            if (prefs == null || save == null || action == null || panel == null || wallpaper == null)
                throw new ArgumentNullException("desktop surface callbacks");
            readPrefs = prefs; savePrefs = save; invoke = action; openPanel = panel;
            chooseWallpaper = wallpaper; this.chooseHapp = chooseHapp;
        }

        internal DesktopMonitorPrefs Pref(string name)
        {
            try { return readPrefs(name) ?? new DesktopMonitorPrefs { device = name, mode = "desktop", dock = true, widgets = true, accent = "#8DB7FF" }; }
            catch { return new DesktopMonitorPrefs { device = name, mode = "desktop", dock = true, widgets = true, accent = "#8DB7FF" }; }
        }
        internal void Save(string name, DesktopMonitorPrefs p) { savePrefs(name, p); }
        internal bool Command(string id)
        {
            try { return invoke(id); }
            catch { return false; }
        }
        internal void Panel(string route) { try { openPanel(route); } catch (Exception ex) { Notice("Не удалось открыть панель", ex.Message); } }
        internal void Wallpaper(string device) { try { chooseWallpaper(device); } catch (Exception ex) { Notice("Обои", ex.Message); } }
        internal void Happ()
        {
            if (Command("vpn")) return;
            if (chooseHapp != null)
            {
                try { chooseHapp(); }
                catch { Notice("HAPP", "Выберите установленное приложение в настройках."); }
            }
            else Notice("HAPP", "Приложение не настроено.");
        }
        internal SystemStatus CurrentStatus { get { return latest; } }
        internal static void Notice(string title, string text)
        {
            MessageBox.Show(text, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        internal static Screen ScreenFor(string device)
        {
            try { return Screen.AllScreens.FirstOrDefault(s => String.Equals(s.DeviceName, device, StringComparison.OrdinalIgnoreCase)) ?? Screen.PrimaryScreen; }
            catch { return Screen.PrimaryScreen; }
        }

        public void Refresh(Display[] displays, SystemStatus status)
        {
            if (disposed) return;
            latest = status;
            // An empty or stale sample is not proof that a monitor was unplugged.
            // Keep editor and file-navigation state while hiding the docks until a valid sample.
            if (displays == null || displays.Length == 0)
            {
                foreach (var dock in docks.Values) if (!dock.IsDisposed) dock.Hide();
                foreach (var key in quickPanels.Keys.ToArray()) ClosePopup(quickPanels,key);
                return;
            }
            var connected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Display d in displays ?? new Display[0])
            {
                if (d == null || String.IsNullOrWhiteSpace(d.name)) continue;
                connected.Add(d.name);
                try
                {
                    var p = Pref(d.name);
                    bool enabled = p.dock && !d.fullscreen && !d.isGame && !String.Equals(p.mode, "game", StringComparison.OrdinalIgnoreCase);
                    DockWindow dock;
                    if (!enabled)
                    {
                        if (docks.TryGetValue(d.name, out dock)) dock.Hide();
                        // Floating launcher/preferences must not cover a game.
                        // The ordinary file window may remain beneath other windows.
                        ClosePopup(quickPanels,d.name);
                        if (d.fullscreen || d.isGame) { HideInactivePopup(launchers, d.name); HideInactivePopup(settings, d.name); }
                        continue;
                    }
                    var s = ScreenFor(d.name);
                    if (s == null || !String.Equals(s.DeviceName, d.name, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!docks.TryGetValue(d.name, out dock) || dock.IsDisposed)
                    {
                        dock = new DockWindow(this, d.name);
                        docks[d.name] = dock;
                    }
                    dock.UpdateDock(s, p, status);
                    if (!dock.Visible) dock.Show();
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }
            foreach (string removed in docks.Keys.Where(k => !connected.Contains(k)).ToArray())
            {
                docks[removed].Dispose(); docks.Remove(removed);
            }
            foreach (var map in new[] { launchers, explorers, settings, quickPanels })
            {
                foreach (string removed in map.Keys.Where(k => !connected.Contains(k)).ToArray())
                    ClosePopup(map, removed);
            }
        }

        static void HideInactivePopup(Dictionary<string, SurfaceDialog> map, string key)
        {
            SurfaceDialog f;
            if (map.TryGetValue(key, out f) && !f.IsDisposed && f.Visible && Form.ActiveForm != f && !f.ContainsFocus) f.Hide();
        }

        static void ClosePopup(Dictionary<string, SurfaceDialog> map, string key)
        {
            SurfaceDialog f;
            if (!map.TryGetValue(key, out f)) return;
            map.Remove(key);
            if (!f.IsDisposed) f.Dispose();
        }

        void ShowPopup(Dictionary<string, SurfaceDialog> map, string device, Func<Screen, SurfaceDialog> create)
        {
            if (disposed) return;
            Screen s = ScreenFor(device);
            if (s == null) return;
            string key = s.DeviceName;
            SurfaceDialog f;
            if (map.TryGetValue(key, out f) && !f.IsDisposed)
            {
                if (f.WindowState == FormWindowState.Minimized) f.WindowState = FormWindowState.Normal;
                if (!f.Visible) f.Show();
                f.BringToFront(); f.Activate(); return;
            }
            try
            {
                f = create(s);
                map[key] = f;
                SurfaceDialog own = f;
                f.FormClosed += delegate
                {
                    SurfaceDialog current;
                    if (map.TryGetValue(key, out current) && ReferenceEquals(current, own)) map.Remove(key);
                };
                f.Show();
                f.Activate();
            }
            catch (Exception ex) { Notice("Рабочее пространство", "Не удалось открыть окно: " + ex.Message); }
        }

        // The two dock buttons share the transient-window slot but NOT its contents.
        public void OpenLauncher(string device) { OpenLaunchSurface(device,false,false); }
        public void OpenSearch(string device) { OpenLaunchSurface(device,true,false); }
        internal void ToggleLauncher(string device){OpenLaunchSurface(device,false,true);}
        internal void ToggleSearch(string device){OpenLaunchSurface(device,true,true);}
        static bool ShouldToggleClosed(bool existingSearch,bool requestedSearch,bool visible,bool toggle)
        {return existingSearch==requestedSearch&&visible&&toggle;}
        void OpenLaunchSurface(string device,bool searchOnly,bool toggle)
        {
            Screen screen=ScreenFor(device);if(screen==null||disposed)return;string key=screen.DeviceName;
            DismissLaunchersExcept(key);
            foreach(var name in quickPanels.Keys.ToArray())ClosePopup(quickPanels,name);
            SurfaceDialog existing;
            if(launchers.TryGetValue(key,out existing)&&!existing.IsDisposed)
            {
                var old=existing as LauncherWindow;
                if(old!=null&&ShouldToggleClosed(old.SearchOnly,searchOnly,old.Visible,toggle)){old.Close();return;}
                if(old==null||old.SearchOnly!=searchOnly)ClosePopup(launchers,key);
            }
            ShowPopup(launchers,key,s=>new LauncherWindow(this,s,searchOnly));
            SurfaceDialog popup;
            if(launchers.TryGetValue(key,out popup)){var window=popup as LauncherWindow;if(window!=null&&!window.IsDisposed)window.FocusInitial();}
        }
        internal void DismissLaunchersExcept(string keep){foreach(var key in launchers.Keys.ToArray()){SurfaceDialog f;if(!String.Equals(key,keep,StringComparison.OrdinalIgnoreCase)&&launchers.TryGetValue(key,out f)&&!f.IsDisposed)f.Close();}}
        internal bool OnDock(Point p){return docks.Values.Any(d=>!d.IsDisposed&&d.Visible&&d.Bounds.Contains(p));}
        // Use the real, currently visible dock on the selected screen. Do not reserve
        // a phantom dock from settings, or a dock belonging to another display.
        internal Rectangle ExplorerWorkArea(Screen screen)
        {
            Rectangle work=screen.WorkingArea;
            if(work.Width<=0||work.Height<=0)work=screen.Bounds;
            DockWindow dock;
            Rectangle occupied=docks.TryGetValue(screen.DeviceName,out dock)&&!dock.IsDisposed&&dock.Visible?dock.Bounds:Rectangle.Empty;
            return ReserveDockSpace(work,occupied,Px(12,MonitorScale(screen)));
        }
        static Rectangle ReserveDockSpace(Rectangle work,Rectangle dock,int gap)
        {
            Rectangle occupied=Rectangle.Intersect(work,dock);
            if(occupied.Width<=0||occupied.Height<=0||work.Width<=0||work.Height<=0)return work;
            // The dock is bottom-aligned. Prefer the full-width area above it. If an
            // abnormally small work area cannot hold the gap, preserve positive space.
            int height=occupied.Top-work.Top;
            if(height<=0)return work; // No usable space above this dock.
            height=Math.Max(1,height-Math.Max(0,gap));
            return new Rectangle(work.X,work.Y,work.Width,height);
        }
        static Rectangle InitialExplorerBounds(Rectangle work,int desiredW,int desiredH,int margin)
        {
            if(work.Width<=0||work.Height<=0)return work;
            int mx=Math.Min(Math.Max(0,margin),(work.Width-1)/2),my=Math.Min(Math.Max(0,margin),(work.Height-1)/2);
            int w=Math.Max(1,Math.Min(desiredW,work.Width-mx*2)),h=Math.Max(1,Math.Min(desiredH,work.Height-my*2));
            return new Rectangle(work.X+(work.Width-w)/2,work.Y+(work.Height-h)/2,w,h);
        }
        public void OpenFiles(string device) { ShowPopup(explorers, device, s => new ExplorerWindow(this, s)); }
        public void OpenSettings(string device) { ShowPopup(settings, device, s => new SettingsWindow(this, s)); }
        internal bool HasVisibleDock(string device){DockWindow dock;return docks.TryGetValue(device,out dock)&&!dock.IsDisposed&&dock.Visible;}
        internal void ToggleQuickPanel(string device,bool calendar)
        {
            var screen=ScreenFor(device);if(screen==null||disposed||!HasVisibleDock(screen.DeviceName))return;
            string key=screen.DeviceName;SurfaceDialog current;
            if(quickPanels.TryGetValue(key,out current)&&!current.IsDisposed&&current.Visible&&((QuickPanelWindow)current).CalendarMode==calendar){ClosePopup(quickPanels,key);return;}
            foreach(var name in quickPanels.Keys.ToArray())ClosePopup(quickPanels,name);
            DismissLaunchersExcept(null);
            ShowPopup(quickPanels,key,s=>new QuickPanelWindow(this,s,calendar));
        }

        // Read only on the owning UI thread (the host exposes this via its UI timer).
        public int VisibleDocks
        {
            get { return docks.Values.Count(d => !d.IsDisposed && d.Visible); }
        }

        // Pure policy checks for the diagnostic runner. Empty array means all checks passed.
        // This does not launch files, change settings or interact with the user's filesystem.
        public static string[] SelfTest()
        {
            var failures = new List<string>();
            if (!LocalPaths.OpenableDocument(".PDF") || !LocalPaths.OpenableDocument(".png"))
                failures.Add("native file viewer: expected document types rejected");
            foreach (string ext in new[] { ".exe", ".cmd", ".ps1", ".js", ".url", ".lnk", ".appref-ms", "" })
                if (LocalPaths.OpenableDocument(ext)) failures.Add("native file viewer: unsafe type accepted: " + ext);
            string rejected;
            if (LocalPaths.IsLocal(@"\\server\share", out rejected) || LocalPaths.IsLocal(@"C:relative", out rejected) || LocalPaths.IsLocal(@"\\?\C:\system", out rejected))
                failures.Add("native file viewer: nonlocal or relative path accepted");
            if (!LocalPaths.IsChild(@"C:\Start Menu\Programs\A.lnk", @"C:\Start Menu\Programs") ||
                LocalPaths.IsChild(@"C:\Start Menu\Programs-Inside\A.lnk", @"C:\Start Menu\Programs"))
                failures.Add("native launcher: shortcut root boundary incorrect");
            if (Theme.Hex(Theme.Accent("#3366AA")) != "#3366AA" || Theme.Accent("not-a-color") != Theme.DefaultAccent)
                failures.Add("native desktop: accent validation");
            var sorted = SortFiles(new[] { new FileItem { Name = "b.txt" }, new FileItem { Name = "Z", Directory = true }, new FileItem { Name = "a.txt" } });
            if (sorted.Count != 3 || !sorted[0].Directory || sorted[1].Name != "a.txt")
                failures.Add("native explorer: directory-first ordering");
            return failures.ToArray();
        }

        static int ListPage(int height,int row){return Math.Max(1,height/Math.Max(1,row));}
        static int ListMaxFirst(int count,int page){return Math.Max(0,count-page);}
        static int ListHit(int y,int row,int page,int first,int count){int n=y/Math.Max(1,row);return y>=0&&n<page&&first+n<count?first+n:-1;}
        static int FindSelectable(int count,int candidate,int step,Func<int,bool> eligible)
        {
            if(count<=0)return -1;int i=Math.Max(0,Math.Min(count-1,candidate));step=step<0?-1:1;
            for(;i>=0&&i<count;i+=step)if(eligible(i))return i;return -1;
        }
        static bool OutsidePress(bool down,bool wasDown,bool inside,bool dock){return down&&!wasDown&&!inside&&!dock;}
        public static string[] ModernUiSelfTest()
        {
            var errors=new List<string>();
            if(ListPage(103,36)!=2||ListPage(10,36)!=1||ListMaxFirst(5,2)!=3||ListMaxFirst(1,2)!=0||ListHit(35,36,2,3,5)!=3||ListHit(36,36,2,3,5)!=4||ListHit(72,36,2,3,5)!=-1||ListHit(-1,36,2,3,5)!=-1||ListHit(36,36,2,3,4)!=-1)errors.Add("native list geometry");
            if(!ShouldToggleClosed(false,false,true,true)||ShouldToggleClosed(false,true,true,true)||ShouldToggleClosed(true,true,false,true)||ShouldToggleClosed(true,true,true,false))errors.Add("launcher and search mode transition");
            Func<int,bool> folder=i=>i!=0&&i!=3;
            if(FindSelectable(5,0,1,folder)!=1||FindSelectable(5,3,-1,folder)!=2||FindSelectable(5,3,1,folder)!=4||FindSelectable(1,0,1,i=>false)!=-1)errors.Add("sidebar group selection policy");
            if(!OutsidePress(true,false,false,false)||OutsidePress(true,true,false,false)||OutsidePress(false,false,false,false)||OutsidePress(true,false,true,false)||OutsidePress(true,false,false,true))errors.Add("native launcher outside-press policy");
            // Physical pixel coordinates, matching the reported 2032x823 Sandbox
            // with a 48px Windows taskbar and our 58px dock 10px above it.
            var work=new Rectangle(0,0,2032,775);var dock=new Rectangle(651,707,730,58);
            Rectangle usable=ReserveDockSpace(work,dock,12),initial=InitialExplorerBounds(usable,1120,700,12);
            if(usable!=new Rectangle(0,0,2032,695)||initial!=new Rectangle(456,12,1120,671)||initial.IntersectsWith(dock))errors.Add("native explorer: dock-free initial and expanded bounds");
            if(ReserveDockSpace(work,Rectangle.Empty,12)!=work||ReserveDockSpace(work,new Rectangle(-800,707,730,58),12)!=work||InitialExplorerBounds(work,1120,700,12)!=new Rectangle(456,37,1120,700))errors.Add("native explorer: hidden or unrelated dock");
            work=new Rectangle(-2560,-200,2560,1350);dock=new Rectangle(-1830,1040,1100,88);
            usable=ReserveDockSpace(work,dock,18);initial=InitialExplorerBounds(usable,1680,1050,18);
            if(usable!=new Rectangle(-2560,-200,2560,1222)||!usable.Contains(initial)||initial.IntersectsWith(dock))errors.Add("native explorer: negative monitor coordinates and scaled gap");
            work=new Rectangle(-4,7,90,110);dock=new Rectangle(0,95,80,40);
            usable=ReserveDockSpace(work,dock,12);initial=InitialExplorerBounds(usable,1120,700,12);
            if(usable!=new Rectangle(-4,7,90,76)||!usable.Contains(initial)||initial.Width<=0||initial.Height<=0||initial.IntersectsWith(dock))errors.Add("native explorer: small work area");
            work=new Rectangle(-4,7,20,8);dock=new Rectangle(-4,10,20,5);
            usable=ReserveDockSpace(work,dock,12);initial=InitialExplorerBounds(usable,1120,700,12);
            if(usable.Height!=1||initial.Width<=0||initial.Height!=1||!usable.Contains(initial)||initial.IntersectsWith(dock)||ReserveDockSpace(work,work,12)!=work)errors.Add("native explorer: tiny and fully occupied work areas");
            errors.AddRange(CornerGeometry.SelfTest());
            foreach(string name in new[]{"folder","document","image","audio","archive","link","back","up","forward","close","minimize","maximize","restore","terminal","app","search","browser","games","settings","start","happ","home","desktop","drive","downloads","video"})
            using(var bitmap=new Bitmap(72,72))
            {
                using(var g=Graphics.FromImage(bitmap)){g.Clear(Color.Transparent);ModernGlyphs.Draw(g,name,new Rectangle(12,12,48,48),Color.White);}
                int painted=0,outside=0;
                for(int y=0;y<72;y++)for(int x=0;x<72;x++)if(bitmap.GetPixel(x,y).A>0){painted++;if(x<12||x>=60||y<12||y>=60)outside++;}
                if(painted<12||outside>0)errors.Add("native UI glyph: "+name);
            }
            return errors.ToArray();
        }
        // In-memory GDI+ drawing test; no screenshot or claim of visual fidelity.
        public static string[] DockSelfTest()
        {
            var failures = new List<string>();
            var withBattery = DockWindow.Weights(true); var withoutBattery = DockWindow.Weights(false);
            if (withBattery.Length != 12 || withoutBattery.Length != 12 || withBattery.Any(v => v <= 0) ||
                withoutBattery.Count(v => v == 0) != 1 || withoutBattery[10] != 0 ||
                Enumerable.Range(0,12).Any(i => i != 10 && withBattery[i] != withoutBattery[i]))
                failures.Add("native dock: column weights");
            if (DockGlyphs.Names.Length != 11 || DockGlyphs.Names.Distinct().Count() != 11)
                failures.Add("native dock: duplicate icon IDs");
            foreach (string glyph in DockGlyphs.Names)
            foreach (bool muted in new[] { false, true })
            {
                using (var bitmap = new Bitmap(72, 72))
                {
                    using (var g = Graphics.FromImage(bitmap)) { g.Clear(Color.Transparent); DockGlyphs.Draw(g,glyph,new Rectangle(12,10,48,48),Color.White,muted); }
                    int painted = 0, outside = 0;
                    for(int y=0;y<bitmap.Height;y++) for(int x=0;x<bitmap.Width;x++) if(bitmap.GetPixel(x,y).A>0)
                    {
                        painted++; if(x<12||x>=60||y<10||y>=58) outside++;
                    }
                    if(painted<12 || outside!=0) failures.Add("native dock icon drawing: "+glyph+" muted="+muted);
                }
            }
            failures.AddRange(RunningTaskStrip.SelfTest());
            failures.AddRange(TaskbarWorkArea.SelfTest());
            failures.AddRange(TaskbarHotkeys.SelfTest());
            failures.AddRange(QuickPanelWindow.SelfTest());
            return failures.ToArray();
        }

        static List<FileItem> SortFiles(IEnumerable<FileItem> items)
        {
            return items.OrderByDescending(x => x.Directory).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            foreach (DockWindow d in docks.Values.ToArray()) if (!d.IsDisposed) d.Dispose();
            docks.Clear();
            foreach (var map in new[] { launchers, explorers, settings, quickPanels })
            {
                foreach (SurfaceDialog f in map.Values.ToArray()) if (!f.IsDisposed) f.Dispose();
                map.Clear();
            }
        }

        static class Theme
        {
            internal static readonly Color Base = Color.FromArgb(17, 23, 32);
            internal static readonly Color Card = Color.FromArgb(28, 39, 53);
            internal static readonly Color Hover = Color.FromArgb(41, 56, 73);
            internal static readonly Color Line = Color.FromArgb(60, 77, 99);
            internal static readonly Color Text = Color.FromArgb(235, 241, 248);
            internal static readonly Color Muted = Color.FromArgb(163, 179, 199);
            internal static readonly Color DefaultAccent = Color.FromArgb(141, 183, 255);
            internal static readonly Font Body = new Font("Segoe UI", 10f, FontStyle.Regular);
            internal static readonly Font Small = new Font("Segoe UI", 9f, FontStyle.Regular);
            internal static readonly Font Strong = new Font("Segoe UI Semibold", 10f, FontStyle.Regular);
            internal static readonly Font Heading = new Font("Segoe UI Semibold", 15f, FontStyle.Regular);
            internal static readonly Font Icon = new Font("Segoe MDL2 Assets", 10f, FontStyle.Regular);

            internal static Color Accent(string value)
            {
                if (!String.IsNullOrEmpty(value) && value.Length == 7 && value[0] == '#')
                {
                    int n;
                    if (Int32.TryParse(value.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out n))
                        return Color.FromArgb((n >> 16) & 255, (n >> 8) & 255, n & 255);
                }
                return DefaultAccent;
            }
            internal static string Hex(Color c) { return String.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B); }
            internal static Color Contrast(Color c)
            {
                double luma = c.R * 0.299 + c.G * 0.587 + c.B * 0.114;
                return luma >= 130 ? Color.FromArgb(13, 25, 40) : Color.White;
            }
            internal static GraphicsPath Rounded(Rectangle r, int radius)
            {
                GraphicsPath p = new GraphicsPath();
                int d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
                if (r.Width < 2 || r.Height < 2 || d < 2) { p.AddRectangle(r); return p; }
                p.AddArc(r.Left, r.Top, d, d, 180, 90);
                p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
                p.CloseFigure(); return p;
            }
            // Window regions have integer edges. Use them as a single silhouette in VM/Sandbox,
            // where Microsoft deliberately disables native DWM rounding.
            // https://learn.microsoft.com/windows/apps/desktop/modernize/ui/apply-rounded-corners
            [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd,int attr,ref int value,int size);
            static bool? forceRegion;
            static bool RegionRequired()
            {
                if(forceRegion.HasValue)return forceRegion.Value;
                bool value=!String.Equals(Environment.GetEnvironmentVariable("DESKTOPSCENES_NATIVE_CORNERS"),"1",StringComparison.Ordinal)
                    || String.Equals(Environment.GetEnvironmentVariable("DESKTOPSCENES_REGION_CORNERS"),"1",StringComparison.Ordinal)
                    || String.Equals(Environment.UserName,"WDAGUtilityAccount",StringComparison.OrdinalIgnoreCase)
                    || SystemInformation.TerminalServerSession;
                try
                {
                    using(var key=Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS"))
                    {
                        if(key!=null)
                        {
                            string model=(Convert.ToString(key.GetValue("SystemManufacturer"))+" "+Convert.ToString(key.GetValue("SystemProductName"))).ToLowerInvariant();
                            value|=model.Contains("virtual")||model.Contains("vmware")||model.Contains("qemu")||model.Contains("kvm")||model.Contains("parallels")||model.Contains("bhyve")||model.Contains("xen");
                        }
                    }
                }catch{}
                forceRegion=value;return value;
            }
            internal static bool TryNativeCorners(Form c)
            {
                if(!c.IsHandleCreated||RegionRequired())return false;
                try
                {
                    Region old=c.Region;c.Region=null;if(old!=null)old.Dispose();
                    int pref=2; if(DwmSetWindowAttribute(c.Handle,33,ref pref,4)!=0)return false;
                    int noBorder=unchecked((int)0xfffffffe);DwmSetWindowAttribute(c.Handle,34,ref noBorder,4);
                    return true; // preference is a hint, not proof of compositor rounding
                }
                catch{return false;}
            }
            internal static void Round(Control c, int radius)
            {
                if (c.Width < 2 || c.Height < 2) return;
                using (var path = Rounded(new Rectangle(0, 0, c.Width, c.Height), radius))
                {
                    Region old = c.Region;
                    c.Region = new Region(path);
                    if (old != null) old.Dispose();
                }
            }
            internal static Panel CardPanel() { return new Panel { BackColor = Card, Padding = new Padding(12) }; }
            internal static Label Caption(string text, bool strong = false)
            {
                return new Label { Text = text, ForeColor = strong ? Text : Muted, Font = strong ? Strong : Small, AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
            }
        }

        // A window Region is a binary mask. Keep only the fully covered pixels in the
        // real (interactive) form and composite the fractional pixels in four tiny owned
        // WS_EX_LAYERED windows. No screenshot of the desktop and no transparent color key.
        sealed class CornerGeometry
        {
            private const int Samples = 8;
            internal readonly int Radius;
            internal readonly byte[,] Alpha;
            internal readonly int[] Inset;
            internal static int FitRadius(int requested, int width, int height)
            {
                return Math.Max(0, Math.Min(Math.Min(64, requested), (Math.Min(width, height) - 1) / 2));
            }
            internal CornerGeometry(int radius)
            {
                Radius = radius; Alpha = new byte[radius, radius]; Inset = new int[radius];
                double radius2 = (double)radius * radius;
                for (int y = 0; y < radius; y++)
                {
                    Inset[y] = radius;
                    for (int x = 0; x < radius; x++)
                    {
                        // The farthest point of this upper-left pixel is its top-left
                        // vertex. Only fully covered pixels may be opaque in the owner.
                        double dx = radius - x, dy = radius - y;
                        if (dx * dx + dy * dy <= radius2)
                        {
                            Alpha[x,y] = 255; Inset[y] = Math.Min(Inset[y], x); continue;
                        }
                        int covered = 0;
                        for (int sy = 0; sy < Samples; sy++)
                        for (int sx = 0; sx < Samples; sx++)
                        {
                            dx = radius - (x + (sx + .5) / Samples);
                            dy = radius - (y + (sy + .5) / Samples);
                            if (dx * dx + dy * dy <= radius2) covered++;
                        }
                        // Even if all samples hit, the exact coverage test failed;
                        // keep the pixel in the fringe and never in both HWNDs.
                        Alpha[x,y] = (byte)Math.Min(254, (covered * 255 + Samples*Samples/2) / (Samples*Samples));
                    }
                }
            }
            internal Region OpaqueRegion(int width, int height)
            {
                var result = new Region(); result.MakeEmpty();
                result.Union(new Rectangle(0, Radius, width, height - Radius * 2));
                for (int y = 0; y < Radius; y++)
                {
                    int left = Inset[y]; int rowWidth = width - 2*left;
                    if (rowWidth <= 0) continue;
                    result.Union(new Rectangle(left, y, rowWidth, 1));
                    result.Union(new Rectangle(left, height-1-y, rowWidth, 1));
                }
                return result;
            }
            static byte Premultiply(byte channel, byte alpha)
            {
                return (byte)((channel * alpha + 127) / 255);
            }
            // Top-down 32-bit DIB: BGRA channels must already be premultiplied for
            // UpdateLayeredWindow(AC_SRC_ALPHA). Avoid GDI+ brush rasterization,
            // fractional coordinate conversion, and unpremultiplied GetPixel.
            internal byte[] Premultiplied(Color color, int corner)
            {
                if (corner < 0 || corner > 3) throw new ArgumentOutOfRangeException("corner");
                var pixels = new byte[Radius * Radius * 4];
                for (int y = 0; y < Radius; y++)
                for (int x = 0; x < Radius; x++)
                {
                    byte a = Alpha[x,y]; if (a == 0 || a == 255) continue;
                    int px = (corner & 1) == 0 ? x : Radius - 1 - x;
                    int py = (corner & 2) == 0 ? y : Radius - 1 - y;
                    int i = (py * Radius + px) * 4;
                    pixels[i] = Premultiply(color.B, a);
                    pixels[i+1] = Premultiply(color.G, a);
                    pixels[i+2] = Premultiply(color.R, a);
                    pixels[i+3] = a;
                }
                return pixels;
            }
            // HRGN membership is evaluated at integer device pixels, like the
            // actual window region, not GDI+ floating-point IsVisible samples.
            [DllImport("gdi32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            static extern bool PtInRegion(IntPtr region, int x, int y);
            internal static string[] SelfTest()
            {
                var errors = new List<string>();
                if (FitRadius(18, 30, 20) != 9 || FitRadius(300, 1000, 1000) != 64 || FitRadius(18, 1, 1) != 0)
                    errors.Add("native corners: clamp");
                foreach (int radius in new[] {2, 8, 17, 18, 36, 54})
                {
                    var shape = new CornerGeometry(radius); bool partial = false, consistent = true;
                    for (int y = 0; y < radius; y++)
                    for (int x = 0; x < radius; x++)
                    {
                        byte a = shape.Alpha[x,y];
                        partial |= a > 0 && a < 255;
                        consistent &= (a == 255) == (x >= shape.Inset[y]);
                        consistent &= a == shape.Alpha[y,x];
                    }
                    if (!partial || !consistent) errors.Add("native corners: mask partition radius=" + radius);
                    int width = radius * 2 + 23, height = radius * 2 + 15;
                    try
                    {
                        using (var region = shape.OpaqueRegion(width, height))
                        using (var bitmap = new Bitmap(width, height))
                        using (var g = Graphics.FromImage(bitmap))
                        {
                            g.PageUnit = GraphicsUnit.Pixel; g.PageScale = 1f;
                            IntPtr hrgn = region.GetHrgn(g);
                            if (hrgn == IntPtr.Zero) throw new InvalidOperationException("HRGN allocation failed");
                            try
                            {
                                for(int corner=0; corner<4; corner++)
                                {
                                    bool regionOk = true;
                                    for (int y=0; y<radius; y++)
                                    for (int x=0; x<radius; x++)
                                    {
                                        int px = (corner & 1) == 0 ? x : width-1-x;
                                        int py = (corner & 2) == 0 ? y : height-1-y;
                                        if (PtInRegion(hrgn,px,py) != (shape.Alpha[x,y] == 255)) regionOk = false;
                                    }
                                    if (!regionOk) errors.Add("native corners: HRGN membership radius=" + radius + " corner=" + corner);
                                }
                                if (!PtInRegion(hrgn,0,radius) || !PtInRegion(hrgn,width-1,radius) ||
                                    !PtInRegion(hrgn,radius,0) || !PtInRegion(hrgn,radius,height-1) ||
                                    PtInRegion(hrgn,-1,radius) || PtInRegion(hrgn,width,radius))
                                    errors.Add("native corners: HRGN edges radius=" + radius);
                            }
                            finally { region.ReleaseHrgn(hrgn); }
                        }
                    }
                    catch (Exception ex) { errors.Add("native corners: HRGN error radius=" + radius + ": " + ex.Message); }
                    try
                    {
                        using (var buffer = new LayerBuffer(radius,radius))
                        {
                            var color = Theme.Base;
                            for(int corner=0; corner<4; corner++)
                            {
                                byte[] expected = shape.Premultiplied(color,corner);
                                buffer.WritePremultiplied(expected);
                                byte[] actual = buffer.ReadPremultiplied();
                                if (!actual.SequenceEqual(expected)) errors.Add("native corners: DIB roundtrip radius=" + radius + " corner=" + corner);
                                if (actual.Length != expected.Length) continue;
                                bool alphaOk = true, rgbOk = true;
                                for (int y=0; y<radius; y++)
                                for (int x=0; x<radius; x++)
                                {
                                    int px = (corner & 1) == 0 ? x : radius-1-x;
                                    int py = (corner & 2) == 0 ? y : radius-1-y;
                                    int i=(py*radius+px)*4;
                                    byte a=shape.Alpha[x,y]; if (a==255) a=0;
                                    alphaOk &= actual[i+3] == a;
                                    rgbOk &= actual[i] == (color.B*a+127)/255 && actual[i+1] == (color.G*a+127)/255 &&
                                             actual[i+2] == (color.R*a+127)/255 && actual[i]<=actual[i+3] &&
                                             actual[i+1]<=actual[i+3] && actual[i+2]<=actual[i+3];
                                }
                                if (!alphaOk) errors.Add("native corners: DIB alpha radius=" + radius + " corner=" + corner);
                                if (!rgbOk) errors.Add("native corners: DIB premultiplication radius=" + radius + " corner=" + corner);
                            }
                        }
                    }
                    catch (Exception ex) { errors.Add("native corners: DIB error radius=" + radius + ": " + ex.Message); }
                }
                return errors.ToArray();
            }
        }

        sealed class CornerLayer : IDisposable
        {
            LayerBuffer buffer;
            PassiveLayerWindow window;
            bool disposed;
            internal bool IsDisposed { get { return disposed || window == null || window.IsDisposed; } }
            internal bool Visible { get { return !IsDisposed && window.Visible; } }
            internal CornerLayer(Form owner, CornerGeometry geometry, int corner, Rectangle bounds)
            {
                try
                {
                    window = new PassiveLayerWindow(bounds, owner.Handle, owner.TopMost, "corner");
                    buffer = new LayerBuffer(geometry.Radius, geometry.Radius);
                    buffer.WritePremultiplied(geometry.Premultiplied(owner.BackColor, corner));
                }
                catch { Dispose(); throw; }
            }
            internal void Place(Rectangle dest)
            {
                if (IsDisposed) throw new ObjectDisposedException("CornerLayer");
                var dirty = new Rectangle(Point.Empty, dest.Size);
                // The native HWND must never take foreground focus from its owner.
                window.ShowPassive(dest);
                if (!window.Visible || window.Handle == IntPtr.Zero) throw new InvalidOperationException("Corner layer could not be shown.");
                buffer.Present(window.Handle, dest, dirty, true);
            }
            public void Dispose()
            {
                if (disposed) return; disposed = true;
                try { if (window != null) window.Dispose(); }
                finally { window = null; if (buffer != null) { buffer.Dispose(); buffer = null; } }
            }
        }

        sealed class CornerFringe : IDisposable
        {
            readonly Form owner;
            readonly Func<int> requestedRadius;
            readonly bool allowNative;
            readonly CornerLayer[] layers = new CornerLayer[4];
            CornerGeometry geometry;
            Rectangle lastBounds;
            Size regionSize;
            int regionRadius;
            bool syncing, disposed, failed, native, opaqueApplied;
            internal CornerFringe(Form owner, Func<int> radius, bool allowNative)
            {
                this.owner = owner; requestedRadius = radius; this.allowNative = allowNative;
                owner.LocationChanged += Changed; owner.Resize += Changed;
                owner.VisibleChanged += Changed; owner.HandleCreated += HandleCreated;
                owner.HandleDestroyed += HandleDestroyed; owner.Disposed += OwnerDisposed;
                Sync();
            }
            void Changed(object sender, EventArgs e) { Sync(); }
            void OwnerDisposed(object sender, EventArgs e) { Dispose(); }
            void HandleCreated(object sender, EventArgs e)
            {
                if (disposed || owner.Disposing) return;
                failed = false; native = allowNative && Theme.TryNativeCorners(owner);
                regionSize = Size.Empty; lastBounds = Rectangle.Empty; opaqueApplied = false;
                Sync();
            }
            void HandleDestroyed(object sender, EventArgs e)
            {
                ClearLayers(); geometry = null; native = false;
                regionSize = Size.Empty; lastBounds = Rectangle.Empty; opaqueApplied = false;
                // The next HandleCreated event restores the ordinary region before
                // composing a fresh fringe. Do not mutate HWND state during destruction.
            }
            void ClearLayers()
            {
                for (int i=0; i<layers.Length; i++)
                {
                    var layer = layers[i]; layers[i] = null;
                    if (layer != null) try { layer.Dispose(); } catch { }
                }
                lastBounds = Rectangle.Empty;
            }
            void Fallback()
            {
                if (owner.IsDisposed || owner.Disposing) return;
                int r = CornerGeometry.FitRadius(requestedRadius(), owner.Width, owner.Height);
                if (!opaqueApplied && regionSize == owner.Size && regionRadius == r) return;
                if (owner.Width < 2 || owner.Height < 2 || r < 2)
                {
                    Region old = owner.Region; owner.Region = null; if (old != null) old.Dispose();
                }
                else Theme.Round(owner,r);
                regionRadius = r; regionSize = owner.Size; opaqueApplied = false;
            }
            Rectangle CornerBounds(Rectangle b, int r, int i)
            {
                return new Rectangle((i&1)==0 ? b.Left : b.Right-r, (i&2)==0 ? b.Top : b.Bottom-r, r, r);
            }
            internal void Sync()
            {
                if (disposed || syncing || owner.Disposing || owner.IsDisposed) return;
                syncing = true;
                try
                {
                    if (native) return;
                    int r = CornerGeometry.FitRadius(requestedRadius(), owner.Width, owner.Height);
                    if (failed || r < 2 || !owner.IsHandleCreated || !owner.Visible || owner.WindowState == FormWindowState.Minimized)
                    {
                        // Keep a normal opaque region while hidden/minimized and before the
                        // first show. Dispose companions so no detached fragment can linger.
                        ClearLayers(); geometry = null; Fallback(); return;
                    }
                    Rectangle bounds = owner.Bounds;
                    if (geometry == null || geometry.Radius != r || layers.Any(l=>l == null || l.IsDisposed))
                    {
                        ClearLayers(); Fallback(); geometry = new CornerGeometry(r);
                        for (int i=0; i<4; i++) layers[i] = new CornerLayer(owner, geometry, i, CornerBounds(bounds,r,i));
                    }
                    if (lastBounds != bounds || layers.Any(l=>!l.Visible))
                    {
                        for (int i=0; i<4; i++) layers[i].Place(CornerBounds(bounds,r,i));
                        lastBounds = bounds;
                    }
                    // Switch to the inscribed region only after all four layered HWND
                    // presentations succeeded. On any failure restore the regular shape.
                    if (!opaqueApplied || regionSize != bounds.Size || regionRadius != r)
                    {
                        Region old = owner.Region;
                        owner.Region = geometry.OpaqueRegion(bounds.Width,bounds.Height);
                        if (old != null) old.Dispose();
                        opaqueApplied = true; regionSize = bounds.Size; regionRadius = r;
                    }
                }
                catch(Exception ex)
                {
                    failed = true; ClearLayers(); geometry = null;
                    Host.Log("Corner layer unavailable: "+ex.GetType().Name+": "+ex.Message);
                    try { opaqueApplied = true; Fallback(); } catch { }
                }
                finally { syncing = false; }
            }
            public void Dispose()
            {
                if (disposed) return; disposed = true;
                owner.LocationChanged -= Changed; owner.Resize -= Changed; owner.VisibleChanged -= Changed;
                owner.HandleCreated -= HandleCreated; owner.HandleDestroyed -= HandleDestroyed; owner.Disposed -= OwnerDisposed;
                ClearLayers(); geometry = null;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct NativePoint { public int X, Y; public NativePoint(int x, int y) { X = x; Y = y; } }
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(NativePoint pt, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint x, out uint y);
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wp, IntPtr lp);

        static float MonitorScale(Screen s)
        {
            try
            {
                var b = s.Bounds;
                uint x, y;
                IntPtr h = MonitorFromPoint(new NativePoint(b.Left + b.Width / 2, b.Top + b.Height / 2), 2);
                if (h != IntPtr.Zero && GetDpiForMonitor(h, 0, out x, out y) == 0 && x > 0)
                    return Math.Max(0.85f, Math.Min(3f, x / 96f));
            }
            catch { }
            return 1f;
        }
        static int Px(int value, float scale) { return Math.Max(1, (int)Math.Round(value * scale)); }

        sealed class SurfaceButton : Button
        {
            bool hovered;
            internal Color AccentColor = Theme.DefaultAccent;
            internal bool Primary;
            internal string Glyph; internal float GlyphScale=1f; internal bool Subtle, GlyphWithText, TileStyle;
            public SurfaceButton(string text, Action click = null)
            {
                Text = text; AccessibleName = text; Font = Theme.Strong; ForeColor = Theme.Text;
                FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0; BackColor = Theme.Card;
                Margin = new Padding(3); TabStop = true; Cursor = Cursors.Hand;
                UseVisualStyleBackColor = false;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
                if (click != null) Click += delegate { click(); };
            }
            protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { hovered = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
            protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Parent != null ? Parent.BackColor : Theme.Base);
                var r = new Rectangle(1, 1, Math.Max(1, Width - 3), Math.Max(1, Height - 3));
                Color color = Primary && Enabled ? AccentColor : hovered && Enabled ? Theme.Hover : Subtle ? (Parent==null?Theme.Base:Parent.BackColor) : Theme.Card;
                Color foreground = !Enabled ? Theme.Muted : Primary ? Theme.Contrast(AccentColor) : Theme.Text;
                using (var path = Theme.Rounded(r, Math.Min(12, Height / 4)))
                using (var b = new SolidBrush(color))
                using (var pen = new Pen(Focused ? AccentColor : Theme.Line))
                {
                    g.FillPath(b, path); if(!Subtle||Focused)g.DrawPath(pen,path);
                }
                if(TileStyle&&!String.IsNullOrEmpty(Glyph)&&Height>=Px(53,GlyphScale))
                {
                    int size=Math.Min(Px(25,GlyphScale),Math.Max(1,Height-Px(34,GlyphScale)));
                    Color ink=AccentColor.R*.299+AccentColor.G*.587+AccentColor.B*.114>=125?AccentColor:Theme.DefaultAccent;
                    ModernGlyphs.Draw(g,Glyph,new Rectangle((Width-size)/2,Math.Max(Px(7,GlyphScale),(Height-size-Px(22,GlyphScale))/2),size,size),ink);
                    TextRenderer.DrawText(g,Text,Font,new Rectangle(Px(5,GlyphScale),Height-Px(27,GlyphScale),Math.Max(1,Width-Px(10,GlyphScale)),Px(21,GlyphScale)),foreground,TextFormatFlags.NoPadding|TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix);return;
                }
                if(!String.IsNullOrEmpty(Glyph)) { int size=Math.Min(Px(21,GlyphScale),Math.Min(Width-6,Height-6)); if(size>0)ModernGlyphs.Draw(g,Glyph,new Rectangle(GlyphWithText?Px(10,GlyphScale):(Width-size)/2,(Height-size)/2,size,size),foreground);if(!GlyphWithText)return;int inset=Px(38,GlyphScale);TextRenderer.DrawText(g,Text,Font,new Rectangle(inset,0,Math.Max(1,Width-inset-Px(5,GlyphScale)),Height),foreground,TextFormatFlags.NoPadding|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix);return; }
                TextRenderer.DrawText(g, Text, Font, new Rectangle(4, 1, Math.Max(1, Width - 8), Math.Max(1, Height - 2)), foreground,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            }
        }

        // Original 24-unit stroke icons: no symbol fonts or dependency on Windows glyph mappings.
        static class DockGlyphs
        {
            internal static readonly string[] Names = { "start", "search", "files", "browser", "games", "happ", "network", "sound", "mic", "battery", "settings" };
            static void Lines(Graphics g, Pen p, params float[] xy)
            {
                var points = new PointF[xy.Length / 2];
                for (int i = 0; i < points.Length; i++) points[i] = new PointF(xy[i * 2], xy[i * 2 + 1]);
                if (points.Length > 1) g.DrawLines(p, points);
            }
            internal static void Draw(Graphics g, string icon, Rectangle target, Color color, bool muted)
            {
                if (target.Width <= 0 || target.Height <= 0 || String.IsNullOrEmpty(icon)) return;
                var state = g.Save();
                try
                {
                    g.TranslateTransform(target.X, target.Y); g.ScaleTransform(target.Width / 24f, target.Height / 24f);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var p = new Pen(color, 1.65f))
                    using (var b = new SolidBrush(color))
                    {
                        p.StartCap = p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                        switch (icon)
                        {
                            case "start":
                                Lines(g,p,12,2.5f,21,7.5f,21,16.5f,12,21.5f,3,16.5f,3,7.5f,12,2.5f);
                                Lines(g,p,3,7.5f,12,12.5f,21,7.5f); Lines(g,p,12,12.5f,12,21.5f); Lines(g,p,7.5f,5,16.5f,10); break;
                            case "search": g.DrawEllipse(p,3,3,13,13); Lines(g,p,14.4f,14.4f,21,21); break;
                            case "files": Lines(g,p,3,19,3,5,10,5,12,8,21,8,21,19,3,19); break;
                            case "browser": g.DrawEllipse(p,3,3,18,18); g.DrawEllipse(p,8,3,8,18); Lines(g,p,3,12,21,12); break;
                            case "games":
                                using (var path = new GraphicsPath()) {
                                    path.StartFigure(); path.AddBezier(7,7,3,7,3,12,2.5f,16); path.AddBezier(2.5f,16,2,20,5,20,7,17);
                                    path.AddLine(7,17,9,15); path.AddLine(9,15,15,15); path.AddLine(15,15,17,17);
                                    path.AddBezier(17,17,19,20,22,20,21.5f,16); path.AddBezier(21.5f,16,21,12,21,7,17,7); path.AddLine(17,7,7,7); path.CloseFigure(); g.DrawPath(p,path);
                                }
                                Lines(g,p,5.5f,11.5f,10,11.5f); Lines(g,p,7.75f,9.25f,7.75f,13.75f); g.FillEllipse(b,15,9.5f,2,2); g.FillEllipse(b,18,12.5f,2,2); break;
                            case "happ":
                                Lines(g,p,12,2.5f,21,6,20,13,17,17.5f,12,21.5f,7,17.5f,4,13,3,6,12,2.5f);
                                // A lock indicates VPN application access, not connection status.
                                g.DrawArc(p,9,7,6,7,180,180); g.DrawRectangle(p,8,11,8,6); break;
                            case "network":
                                g.DrawRectangle(p,9,3,6,5); g.DrawRectangle(p,3,16,6,5); g.DrawRectangle(p,15,16,6,5);
                                Lines(g,p,12,8,12,12,6,12,6,16); Lines(g,p,12,12,18,12,18,16);
                                if(muted) Lines(g,p,3,3,21,21); break;
                            case "sound":
                                Lines(g,p,3,9,7,9,12,5,12,19,7,15,3,15,3,9);
                                if (muted) { Lines(g,p,16,9,21,15); Lines(g,p,21,9,16,15); }
                                else { g.DrawArc(p,10,8,8,8,-55,110); g.DrawArc(p,8,5,14,14,-53,106); } break;
                            case "mic":
                                using(var path=Theme.Rounded(new Rectangle(9,3,6,12),3)) g.DrawPath(p,path);
                                g.DrawArc(p,5,8,14,11,0,180); Lines(g,p,12,19,12,22,8,22); Lines(g,p,12,22,16,22);
                                if (muted) Lines(g,p,3,3,21,21); break;
                            case "battery": g.DrawRectangle(p,2,6,18,12); Lines(g,p,22,10,22,14); break;
                            case "settings":
                                g.DrawEllipse(p,7,7,10,10); g.DrawEllipse(p,10,10,4,4);
                                for(int i=0;i<8;i++){double a=i*Math.PI/4; Lines(g,p,12+(float)Math.Cos(a)*5.5f,12+(float)Math.Sin(a)*5.5f,12+(float)Math.Cos(a)*9.5f,12+(float)Math.Sin(a)*9.5f);} break;
                        }
                    }
                }
                finally { g.Restore(state); }
            }
        }

        sealed class DockButton : Button
        {
            bool hovered;
            string value = "";
            internal readonly string Glyph;
            internal Color AccentColor = Theme.DefaultAccent;
            internal bool Primary, Muted;
            internal float UiScale = 1f;
            internal DockButton(string glyph, string name, Action action)
            {
                Glyph = glyph; Text = name; AccessibleName = name; Font = Theme.Small;
                BackColor = Theme.Base; FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0;
                ForeColor = Theme.Text; UseVisualStyleBackColor = false; Cursor = Cursors.Hand;
                Dock = DockStyle.Fill; Margin = new Padding(2); TabStop = true;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
                Click += delegate { action(); };
            }
            internal void SetReadout(string text, string name, bool muted = false)
            {
                text = text ?? ""; name = name ?? Text;
                if (AccessibleName != name) AccessibleName = name;
                if (value != text || Muted != muted) { value = text; Muted = muted; Invalidate(); }
            }
            protected override void OnMouseEnter(EventArgs e) { hovered = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { hovered = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
            protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
            protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics; g.Clear(Theme.Base); g.SmoothingMode = SmoothingMode.AntiAlias;
                if (Width < 4 || Height < 4) return;
                // Do not draw dark custom accents as unreadable strokes against the dark dock.
                double luminance = AccentColor.R*0.299 + AccentColor.G*0.587 + AccentColor.B*0.114;
                Color ink = luminance >= 125 ? AccentColor : Theme.Text;
                Color fg = !Enabled ? Theme.Muted : Primary ? Theme.Contrast(AccentColor) : hovered || Focused ? Theme.Text : ink;
                if (Primary || hovered || Focused)
                {
                    var r = new Rectangle(1,1,Width-3,Height-3);
                    using(var path=Theme.Rounded(r,Px(11,UiScale)))
                    using(var b=new SolidBrush(Primary ? AccentColor : Theme.Hover)) g.FillPath(b,path);
                    if (Focused) using(var path=Theme.Rounded(r,Px(11,UiScale))) using(var pen=new Pen(Primary ? fg : AccentColor)) g.DrawPath(pen,path);
                }
                int padding=Px(4,UiScale), gap=Px(4,UiScale);
                int size=Math.Min(Px(22,UiScale),Math.Min(Width-padding*2,Height-padding*2));
                var flags=TextFormatFlags.NoPadding|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis;
                // Explicit pixel font keeps clock/readouts proportional across monitor DPI.
                using (var readoutFont=new Font("Segoe UI",Math.Max(10f,13f*UiScale),FontStyle.Regular,GraphicsUnit.Pixel))
                {
                    Color textColor=Enabled?Theme.Text:Theme.Muted;
                    if (String.IsNullOrEmpty(Glyph)) { TextRenderer.DrawText(g,value,readoutFont,new Rectangle(padding,0,Math.Max(1,Width-padding*2),Height),textColor,flags); return; }
                    if (size < 3) return;
                    int labelWidth=String.IsNullOrEmpty(value)?0:TextRenderer.MeasureText(g,value,readoutFont,new Size(1000,Height),TextFormatFlags.NoPadding|TextFormatFlags.SingleLine).Width;
                    bool showText=labelWidth>0 && size+gap+labelWidth+padding*2<=Width;
                    int total=size+(showText?gap+labelWidth:0), left=(Width-total)/2;
                    DockGlyphs.Draw(g,Glyph,new Rectangle(left,(Height-size)/2,size,size),fg,Muted);
                    if (showText) TextRenderer.DrawText(g,value,readoutFont,new Rectangle(left+size+gap,0,labelWidth,Height),textColor,flags);
                }
            }
        }

        sealed class DockWindow : Form
        {
            readonly DesktopSurfaceManager manager;
            readonly string device;
            readonly TableLayoutPanel layout;
            readonly DockButton start, search, files, browser, games, happ, network, sound, mic, clock, battery, gear;
            readonly RunningTaskStrip tasks;
            readonly TaskbarWorkArea appbar = new TaskbarWorkArea();
            readonly ToolTip tips = new ToolTip();
            readonly CornerFringe corners;
            string geometryKey;
            Color accent = Theme.DefaultAccent;
            float dockScale = 1f;
            // Fixed group weights: system readings have room for icon + value.
            internal static float[] Weights(bool widgets)
            {
                return new[] {1f,1f,1f,1f,1f,1f,1f,1f,1.65f,1f,widgets?1.65f:0f,1.45f};
            }
            public DockWindow(DesktopSurfaceManager manager, string device)
            {
                this.manager = manager; this.device = device;
                Text = "DesktopScenes · Рабочая панель " + device; ShowInTaskbar = false;
                FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual;
                AutoScaleMode = AutoScaleMode.None; TopMost = true; BackColor = Theme.Base;
                DoubleBuffered = true;
                layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = 13, BackColor = Theme.Base, Margin = Padding.Empty, Padding = Padding.Empty };
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                start = Make("start", "Пуск", delegate { manager.ToggleLauncher(device); }); start.Primary = true;
                search = Make("search", "Поиск приложений и действий", delegate { manager.ToggleSearch(device); });
                files = Make("files", "Файлы", delegate { manager.OpenFiles(device); });
                browser = Make("browser", "Браузер", delegate { manager.Command("open_browser"); });
                games = Make("games", "Игры и Stream Deck", delegate { manager.Panel("/games"); });
                gear = Make("settings", "Настройки монитора", delegate { manager.OpenSettings(device); });
                network = Make("network", "Сеть и быстрые настройки", delegate { manager.ToggleQuickPanel(device,false); });
                happ = Make("happ", "HAPP", manager.Happ);
                sound = Make("sound", "Звук и быстрые настройки", delegate { manager.ToggleQuickPanel(device,false); });
                mic = Make("mic", "Микрофон", delegate { if (!manager.Command("mic")) Notice("Микрофон", "Служба недоступна."); });
                battery = Make("battery", "Заряд устройств", ShowBatteries);
                clock = Make("", "Календарь и уведомления", delegate { manager.ToggleQuickPanel(device,true); });
                Controls.Add(layout);
                var buttons = Buttons;
                for (int i = 0; i < buttons.Length; i++)
                {
                    layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f/buttons.Length));
                    layout.Controls.Add(buttons[i], i < 6 ? i : i + 1, 0);
                    tips.SetToolTip(buttons[i], buttons[i].Text);
                }
                tasks = new RunningTaskStrip(device) { Dock = DockStyle.Fill, Margin = Padding.Empty };
                layout.ColumnStyles.Insert(6,new ColumnStyle(SizeType.Percent,40));
                layout.Controls.Add(tasks,6,0);
                tips.InitialDelay = 300; tips.AutoPopDelay = 3500;
                tips.SetToolTip(happ, "Открыть HAPP; состояние VPN здесь не определяется");
                corners = new CornerFringe(this, delegate { return Px(18,dockScale); }, false);
            }
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams p = base.CreateParams;
                    p.ExStyle |= 0x08000000 | 0x00000080; // WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW
                    return p;
                }
            }
            DockButton[] Buttons { get { return new[] { start, search, files, browser, games, gear, network, happ, sound, mic, battery, clock }; } }
            DockButton Make(string glyph,string name,Action a) { return new DockButton(glyph,name,delegate{manager.DismissLaunchersExcept(glyph=="start"||glyph=="search"?device:null);a();}); }

            internal void UpdateDock(Screen s, DesktopMonitorPrefs p, SystemStatus status)
            {
                float scale = DesktopSurfaceManager.MonitorScale(s); Rectangle work = s.WorkingArea;
                int border = Px(10,scale);
                Rectangle reserved;
                if(Visible && appbar.TryReserve(Handle,s.Bounds,Px(58,scale)+border*2,out reserved)) work=reserved;
                int w = Math.Max(1,work.Width-border*2);
                int h = Math.Max(1,Math.Min(Px(58,scale),work.Height-border*2));
                Color newAccent=Theme.Accent(p.accent);
                string key=String.Join("|",new[]{work.X.ToString(),work.Y.ToString(),work.Width.ToString(),work.Height.ToString(),w.ToString(),h.ToString(),p.widgets.ToString(),newAccent.ToArgb().ToString(),scale.ToString(CultureInfo.InvariantCulture)});
                if (geometryKey != key)
                {
                    geometryKey=key; accent=newAccent; dockScale=scale;
                    SuspendLayout(); layout.SuspendLayout();
                    Bounds=new Rectangle(work.Left+(work.Width-w)/2,work.Bottom-h-border,w,h);
                    Padding=new Padding(Px(6,scale));
                    battery.Visible=p.widgets;
                    layout.ColumnStyles.Clear();
                    var weights=Weights(p.widgets); var total=weights.Sum();
                    float controls = Math.Min(75f, 100f * Px(p.widgets?690:610,scale) / Math.Max(1,w));
                    for(int i=0;i<weights.Length;i++){if(i==6)layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f-controls));layout.ColumnStyles.Add(weights[i]==0?new ColumnStyle(SizeType.Absolute,0):new ColumnStyle(SizeType.Percent,weights[i]*controls/total));}
                    tasks.SetStyle(scale,accent);
                    foreach(var b in Buttons){b.AccentColor=accent;b.UiScale=scale;b.Margin=new Padding(Px(2,scale));b.Invalidate();}
                    layout.ResumeLayout(true);ResumeLayout(true);
                    corners.Sync();
                }
                tasks.RefreshTasks();
                string time=DateTime.Now.ToString("HH:mm",CultureInfo.InvariantCulture);
                string date=DateTime.Now.ToString("dddd, dd MMMM yyyy",CultureInfo.GetCultureInfo("ru-RU"));
                clock.SetReadout(time,"Время "+time+", "+date);tips.SetToolTip(clock,date);
                string networkText=status==null||String.IsNullOrWhiteSpace(status.network)?"Состояние сети недоступно":status.network;
                network.SetReadout("","Сеть: "+networkText,networkText=="Нет локального подключения"); tips.SetToolTip(network,networkText);
                int? value=status==null?(int?)null:status.volume;bool? muted=status==null?(bool?)null:status.outputMuted;
                string soundText=muted==true?"Без звука":value.HasValue?"Звук "+value.Value+"%":"Звук: нет данных";
                sound.SetReadout(muted==true?"—":value.HasValue?value.Value+"%":"—",soundText,muted==true);
                bool? micState=status==null?(bool?)null:status.micMuted;
                string micText=!micState.HasValue?"Состояние микрофона недоступно":(status.inputName??"Микрофон")+(micState.Value?" (выключен)":" (включен)");
                mic.SetReadout("",micText,micState==true);mic.Enabled=micState.HasValue;
                tips.SetToolTip(mic,micText);tips.SetToolTip(sound,status==null?soundText:(status.outputName??"Устройство вывода")+" — "+soundText);
                var readings=status!=null&&status.batteries!=null?status.batteries.Where(b=>b!=null&&b.percent.HasValue).ToArray():new BatteryReading[0];
                string charge=readings.Length==0?"—":readings.Min(b=>b.percent.Value)+"%";
                battery.SetReadout(charge,"Минимальный заряд устройств: "+charge);
                tips.SetToolTip(battery,readings.Length==0?"Windows не передала достоверные уровни заряда":String.Join(Environment.NewLine,readings.Select(b=>b.name+": "+b.percent.Value+"%").ToArray()));
            }

            void ShowSound()
            {
                var menu = new ContextMenuStrip { BackColor = Theme.Card, ForeColor = Theme.Text, Font = Theme.Body, ShowImageMargin = false };
                var current = manager.CurrentStatus;
                menu.Items.Add("Громче", null, delegate { manager.Command("volume_up"); });
                menu.Items.Add("Тише", null, delegate { manager.Command("volume_down"); });
                var mute = menu.Items.Add(current != null && current.outputMuted == true ? "Включить звук" : "Выключить звук", null, delegate { if (!manager.Command("output_mute")) Notice("Звук", "Устройство вывода недоступно."); });
                mute.Enabled = current != null && current.outputMuted.HasValue;
                menu.Items.Add("Настройки звука Windows", null, delegate { manager.Command("audio"); });
                menu.Closed += delegate { menu.Dispose(); };
                menu.Show(sound, new Point(0, 0), ToolStripDropDownDirection.AboveRight);
            }

            void ShowBatteries()
            {
                var menu = new ContextMenuStrip { BackColor = Theme.Card, ForeColor = Theme.Text, Font = Theme.Small, ShowImageMargin = false };
                var b = manager.CurrentStatus;
                if (b == null || b.batteries == null || b.batteries.Length == 0)
                    menu.Items.Add("Windows не передала данные заряда").Enabled = false;
                else foreach (var x in b.batteries.Where(x => x != null))
                    menu.Items.Add((x.name ?? "Устройство") + "  ·  " + (x.percent.HasValue ? x.percent.Value.ToString(CultureInfo.InvariantCulture) + "%" : "недоступно") + "  ·  " + (x.source ?? "Windows")).Enabled = false;
                menu.Closed += delegate { menu.Dispose(); };
                menu.Show(battery, new Point(0, 0), ToolStripDropDownDirection.AboveRight);
            }

            // Reserve actual Windows work area while the dock is visible; release it for games or exit.
            protected override void OnVisibleChanged(EventArgs e){base.OnVisibleChanged(e);if(!Visible&&appbar!=null)appbar.Release();geometryKey=null;}
            protected override void OnHandleDestroyed(EventArgs e){if(appbar!=null)appbar.Release();base.OnHandleDestroyed(e);}
            protected override void WndProc(ref Message m){if(appbar!=null){if(appbar.IsExplorerRestart(m.Msg))appbar.ForgetRegistration();else if(appbar.IsPositionChange(m.Msg,m.WParam))appbar.InvalidatePosition();}base.WndProc(ref m);}
            // Single silhouette: no second inset contour conflicting with the rounded region.
            protected override void OnPaint(PaintEventArgs e){base.OnPaint(e);}
            protected override void Dispose(bool disposing)
            {
                if (disposing) { appbar.Release(); if (corners != null) corners.Dispose(); tips.Dispose(); }
                base.Dispose(disposing);
            }
        }

        abstract class SurfaceDialog : Form
        {
            protected readonly DesktopSurfaceManager Manager;
            protected readonly string Device;
            protected readonly float Dpi;
            protected readonly Color Accent;
            protected readonly Panel Content;
            readonly bool resizable;
            bool expanded;
            readonly CornerFringe corners;
            Rectangle restoredBounds;
            Size restoredMinimumSize;
            SurfaceButton maximize;
            public SurfaceDialog(DesktopSurfaceManager manager, Screen screen, string title, int logicalW, int logicalH, bool resize = false)
            {
                Manager = manager; Device = screen.DeviceName; Dpi = DesktopSurfaceManager.MonitorScale(screen); Accent = Theme.Accent(manager.Pref(Device).accent);
                resizable = resize; Text = "DesktopScenes · " + title; AutoScaleMode = AutoScaleMode.None;
                ShowInTaskbar = resize; FormBorderStyle = FormBorderStyle.None;
                BackColor = Theme.Base; ForeColor = Theme.Text; Font = Theme.Body;
                StartPosition = FormStartPosition.Manual; DoubleBuffered = true; KeyPreview = true;
                TopMost = !resize;
                var work = resize?manager.ExplorerWorkArea(screen):screen.WorkingArea;
                int margin = Px(12, Dpi);
                if(resize)
                {
                    Bounds=InitialExplorerBounds(work,Px(logicalW,Dpi),Px(logicalH,Dpi),margin);
                    MinimumSize=new Size(Math.Min(Width,Px(560,Dpi)),Math.Min(Height,Px(360,Dpi)));
                }
                else
                {
                    int width=Math.Max(160,Math.Min(Px(logicalW,Dpi),work.Width-margin*2));
                    int usableHeight=Math.Max(1,work.Height-margin*2-Px(70,Dpi));
                    int height=Math.Max(Math.Min(140,work.Height),Math.Min(Px(logicalH,Dpi),usableHeight));
                    Bounds=new Rectangle(work.Left+Math.Max(0,(work.Width-width)/2),work.Top+Math.Max(0,work.Height-height-Px(90,Dpi)),width,height);
                }
                Padding = new Padding(Px(12, Dpi));

                var head = new Panel { Dock = DockStyle.Top, Height = Px(49, Dpi), BackColor = Theme.Base };
                var caption = new Label { Text = title, Dock = DockStyle.Fill, Font = Theme.Heading, ForeColor = Theme.Text, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Padding = new Padding(Px(7, Dpi), 0, 0, 0) };
                var close = new SurfaceButton("Закрыть", Close) { Dock = DockStyle.Right, Width = Px(45, Dpi), AccentColor = Accent, Glyph="close", GlyphScale=Dpi, Subtle=true };
                if (resize)
                {
                    var buttons = new TableLayoutPanel { Dock = DockStyle.Right, Width = Px(138, Dpi), ColumnCount = 3, RowCount = 1, Margin = Padding.Empty, BackColor = Theme.Base };
                    for (int i = 0; i < 3; i++) buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3));
                    buttons.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                    var minimize = Btn("−", delegate { WindowState = FormWindowState.Minimized; }); minimize.AccessibleName = "Свернуть";
                    maximize = Btn("□", ToggleExpanded); maximize.AccessibleName = "Развернуть";
                    close.Text = "×"; close.AccessibleName = "Закрыть"; close.Font = Theme.Heading;
                    minimize.Glyph="minimize"; maximize.Glyph="maximize"; close.Glyph="close";
                    foreach (var b in new[] {minimize,maximize,close}) {b.Subtle=true;b.GlyphScale=Dpi;}
                    foreach (var b in new[] { minimize, maximize, close }) { b.Dock = DockStyle.Fill; b.Margin = new Padding(P(3), P(6), P(3), P(6)); }
                    buttons.Controls.Add(minimize, 0, 0); buttons.Controls.Add(maximize, 1, 0); buttons.Controls.Add(close, 2, 0);
                    head.Controls.Add(caption); head.Controls.Add(buttons);
                }
                else { head.Controls.Add(caption); head.Controls.Add(close); }
                MouseEventHandler drag = delegate(object sender, MouseEventArgs e)
                {
                    if (!expanded && e.Button == MouseButtons.Left && ReleaseCapture()) SendMessage(Handle, 0x00A1, new IntPtr(2), IntPtr.Zero);
                };
                head.MouseDown += drag; caption.MouseDown += drag;
                Content = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Base, Padding = new Padding(Px(6, Dpi)) };
                Controls.Add(Content); Controls.Add(head);
                corners = new CornerFringe(this, delegate { return Px(17,Dpi); }, true);
                KeyDown += delegate(object sender, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) { Close(); e.Handled = true; } };
            }
            void ToggleExpanded()
            {
                if (!resizable) return;
                if (!expanded)
                {
                    var screen = Screen.FromControl(this);
                    restoredBounds = Bounds;
                    restoredMinimumSize=MinimumSize;
                    Rectangle work=Manager.ExplorerWorkArea(screen);
                    expanded = true;
                    // A window dragged to a smaller monitor must fit there even if
                    // its original minimum tracking size was calculated elsewhere.
                    MinimumSize=new Size(Math.Min(restoredMinimumSize.Width,work.Width),Math.Min(restoredMinimumSize.Height,work.Height));
                    Bounds = work;
                }
                else
                {
                    expanded = false;
                    MinimumSize=restoredMinimumSize;
                    Bounds = restoredBounds;
                }
                maximize.Text = expanded ? "❐" : "□"; maximize.Glyph=expanded?"restore":"maximize";
                maximize.AccessibleName = expanded ? "Восстановить" : "Развернуть";
                maximize.Invalidate();
            }
            protected override void Dispose(bool disposing)
            {
                if (disposing && corners != null) corners.Dispose();
                base.Dispose(disposing);
            }
            protected override void OnPaint(PaintEventArgs e){base.OnPaint(e);}
            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (!resizable || expanded || m.Msg != 0x0084 || m.Result.ToInt32() != 1) return;
                Point p = PointToClient(Cursor.Position); int b = Px(8, Dpi);
                bool left = p.X < b, right = p.X > ClientSize.Width - b, top = p.Y < b, bottom = p.Y > ClientSize.Height - b;
                if (left && top) m.Result = new IntPtr(13);
                else if (right && top) m.Result = new IntPtr(14);
                else if (left && bottom) m.Result = new IntPtr(16);
                else if (right && bottom) m.Result = new IntPtr(17);
                else if (left) m.Result = new IntPtr(10);
                else if (right) m.Result = new IntPtr(11);
                else if (top) m.Result = new IntPtr(12);
                else if (bottom) m.Result = new IntPtr(15);
            }
            protected SurfaceButton Btn(string label, Action action) { return new SurfaceButton(label, action) { AccentColor = Accent }; }
            protected SurfaceButton IconBtn(string label,string glyph,Action action){return new SurfaceButton(label,action){AccentColor=Accent,Glyph=glyph,GlyphScale=Dpi,Subtle=true,Dock=DockStyle.Fill};}
            protected int P(int n) { return Px(n, Dpi); }
            protected TextBox Box(string text = "", bool readOnly = false)
            {
                return new TextBox { Text = text, ReadOnly = readOnly, BorderStyle = BorderStyle.FixedSingle, ForeColor = Theme.Text, BackColor = Theme.Card, Font = Theme.Body };
            }
            protected Label Info(string text) { return new Label { Text = text, ForeColor = Theme.Muted, Font = Theme.Small, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true }; }
            protected FlowLayoutPanel ButtonsRow()
            {
                return new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, FlowDirection = FlowDirection.LeftToRight, AutoScroll = true, BackColor = Theme.Base, Margin = Padding.Empty };
            }
            protected void AddButton(FlowLayoutPanel p, string label, Action action, int w = 120)
            {
                p.Controls.Add(new SurfaceButton(label, action) { AccentColor = Accent, Width = P(w), Height = P(36) });
            }
        }


        // Own controls for real system status and actions. Windows notifications
        // remain owned by the OS; the panel does not claim to mirror third-party toasts.
        sealed class QuickPanelWindow : SurfaceDialog
        {
            readonly bool calendarMode;
            internal bool CalendarMode{get{return calendarMode;}}
            readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer{Interval=100};
            bool wasDown,closing;
            int ticks;
            Label volume,network,peripherals,microphone,monthTitle;
            SurfaceButton mute,mic,snow;
            TableLayoutPanel days;
            DateTime month=new DateTime(DateTime.Today.Year,DateTime.Today.Month,1);
            [DllImport("user32.dll")]static extern short GetAsyncKeyState(int key);
            static bool MousePressed(){return (GetAsyncKeyState(1)&0x8000)!=0||(GetAsyncKeyState(2)&0x8000)!=0;}
            public QuickPanelWindow(DesktopSurfaceManager manager,Screen screen,bool calendar)
                :base(manager,screen,calendar?"Календарь и уведомления":"Быстрые настройки",calendar?430:520,calendar?440:510)
            {
                calendarMode=calendar;
                Rectangle work=manager.ExplorerWorkArea(screen);
                Bounds=new Rectangle(Math.Max(work.Left,work.Right-Width-P(12)),Math.Max(work.Top,work.Bottom-Height-P(12)),Math.Min(Width,work.Width),Math.Min(Height,work.Height));
                if(calendar)BuildCalendar();else BuildControls();
                wasDown=MousePressed();
                timer.Tick+=delegate{
                    if(closing||!Visible)return;bool down=MousePressed();
                    if(OutsidePress(down,wasDown,Bounds.Contains(Cursor.Position),Manager.OnDock(Cursor.Position))){Close();return;}
                    wasDown=down;if(++ticks%5==0&&!calendarMode)RefreshStatus();
                };
                Shown+=delegate{wasDown=MousePressed();timer.Start();};
                Deactivate+=delegate{if(!closing&&IsHandleCreated)try{BeginInvoke((Action)delegate{if(!closing&&Visible&&!ContainsFocus&&!(MousePressed()&&Manager.OnDock(Cursor.Position)))Close();});}catch(InvalidOperationException){}};
            }
            TableLayoutPanel Grid(int cols,int rows)
            {
                var grid=new TableLayoutPanel{Dock=DockStyle.Fill,BackColor=Theme.Base,ColumnCount=cols,RowCount=rows,Margin=Padding.Empty,Padding=Padding.Empty};
                for(int i=0;i<cols;i++)grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/cols));
                for(int i=0;i<rows;i++)grid.RowStyles.Add(new RowStyle(SizeType.Percent,100f/rows));
                return grid;
            }
            Label Readout(string text)
            {
                return new Label{Text=text,Font=Theme.Strong,ForeColor=Theme.Text,BackColor=Theme.Card,Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true,Padding=new Padding(P(8),0,P(5),0),Margin=new Padding(P(3))};
            }
            SurfaceButton Tile(string label,Action action)
            {
                return new SurfaceButton(label,action){AccentColor=Accent,Font=Theme.Body,Dock=DockStyle.Fill,Margin=new Padding(P(3)),GlyphScale=Dpi};
            }
            void Wide(TableLayoutPanel g,Control c,int row){g.Controls.Add(c,0,row);g.SetColumnSpan(c,g.ColumnCount);}
            void Act(string id,bool close)
            {
                if(close)Close();
                if(!Manager.Command(id))Notice("Быстрые настройки","Действие недоступно. Проверьте устройство или настройки Windows.");
            }
            void SetMode(string mode)
            {
                try{var p=Manager.Pref(Device);p.mode=mode;Manager.Save(Device,p);Close();}
                catch(Exception e){Notice("Режим монитора",e.Message);}
            }
            void ToggleSnow()
            {
                try{var p=Manager.Pref(Device);p.snow=!p.snow;Manager.Save(Device,p);RefreshStatus();}
                catch(Exception e){Notice("Снег",e.Message);}
            }
            void BuildControls()
            {
                var grid=Grid(3,10);Content.Controls.Add(grid);
                volume=Readout("Звук: нет данных");Wide(grid,volume,0);
                grid.Controls.Add(Tile("Тише",delegate{Act("volume_down",false);}),0,1);
                mute=Tile("Без звука",delegate{Act("output_mute",false);});grid.Controls.Add(mute,1,1);
                grid.Controls.Add(Tile("Громче",delegate{Act("volume_up",false);}),2,1);
                network=Readout("Сеть: нет данных");grid.Controls.Add(network,0,2);grid.SetColumnSpan(network,2);
                grid.Controls.Add(Tile("Сеть Windows",delegate{Act("network",true);}),2,2);
                microphone=Readout("Микрофон: нет данных");grid.Controls.Add(microphone,0,3);grid.SetColumnSpan(microphone,2);
                mic=Tile("Микрофон",delegate{Act("mic",false);});grid.Controls.Add(mic,2,3);
                peripherals=Readout("Заряд: нет данных");grid.Controls.Add(peripherals,0,4);grid.SetColumnSpan(peripherals,2);
                grid.Controls.Add(Tile("Bluetooth",delegate{Act("windows_bluetooth",true);}),2,4);
                grid.Controls.Add(Tile("Открыть HAPP",delegate{Close();Manager.Happ();}),0,5);
                grid.Controls.Add(Tile("Wi-Fi",delegate{Act("wifi",true);}),1,5);
                grid.Controls.Add(Tile("Звук Windows",delegate{Act("audio",true);}),2,5);
                grid.Controls.Add(Tile("Рабочий",delegate{SetMode("desktop");}),0,6);
                grid.Controls.Add(Tile("Игровой",delegate{SetMode("game");}),1,6);
                grid.Controls.Add(Tile("Дизайнер",delegate{SetMode("design");}),2,6);
                snow=Tile("Снег",ToggleSnow);grid.Controls.Add(snow,0,7);
                grid.Controls.Add(Tile("Оформление",delegate{Close();Manager.OpenSettings(Device);}),1,7);
                grid.Controls.Add(Tile("Stream Deck",delegate{Close();Manager.Panel("/games");}),2,7);
                Wide(grid,Tile("Вернуть штатную панель Windows",delegate{Act("show_native_taskbar",true);}),8);
                Wide(grid,Info("Ctrl+Alt+Shift: F7 Пуск · F8 поиск · F9 файлы · F10 настройки · F11 восстановление"),9);
                RefreshStatus();
            }
            void RefreshStatus()
            {
                if(volume==null)return;var s=Manager.CurrentStatus;
                int? v=s==null?(int?)null:s.volume;bool? m=s==null?(bool?)null:s.outputMuted;
                volume.Text="Звук: "+(m==true?"выключен":v.HasValue?v.Value+"%":"нет данных")+(s!=null&&!String.IsNullOrEmpty(s.outputName)?"  ·  "+s.outputName:"");
                mute.Enabled=m.HasValue;mute.Text=m==true?"Включить":"Без звука";
                network.Text="Сеть: "+(s==null||String.IsNullOrWhiteSpace(s.network)?"нет данных":s.network);
                bool? mm=s==null?(bool?)null:s.micMuted;
                microphone.Text="Микрофон: "+(!mm.HasValue?"нет данных":mm.Value?"выключен":"включён");
                mic.Enabled=mm.HasValue;mic.Text=mm==true?"Включить":"Выключить";
                var readings=s!=null&&s.batteries!=null?s.batteries.Where(b=>b!=null&&b.percent.HasValue).ToArray():new BatteryReading[0];
                peripherals.Text=readings.Length==0?"Заряд устройств: нет данных":String.Join("  ·  ",readings.Take(3).Select(b=>(b.name??"Устройство")+" "+b.percent.Value+"%").ToArray());
                var p=Manager.Pref(Device);snow.Text=p.snow?"Снег: вкл.":"Снег: выкл.";
            }
            static int MondayOffset(DateTime first){return ((int)first.DayOfWeek+6)%7;}
            void BuildCalendar()
            {
                var grid=Grid(1,1);grid.RowCount=5;grid.RowStyles.Clear();
                grid.RowStyles.Add(new RowStyle(SizeType.Percent,14));grid.RowStyles.Add(new RowStyle(SizeType.Percent,58));
                grid.RowStyles.Add(new RowStyle(SizeType.Percent,12));grid.RowStyles.Add(new RowStyle(SizeType.Percent,10));grid.RowStyles.Add(new RowStyle(SizeType.Percent,6));
                Content.Controls.Add(grid);
                var nav=Grid(3,1);nav.ColumnStyles.Clear();nav.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,20));nav.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,60));nav.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,20));
                nav.Controls.Add(Tile("‹",delegate{MoveMonth(-1);}),0,0);
                monthTitle=Readout("");monthTitle.TextAlign=ContentAlignment.MiddleCenter;nav.Controls.Add(monthTitle,1,0);
                nav.Controls.Add(Tile("›",delegate{MoveMonth(1);}),2,0);grid.Controls.Add(nav,0,0);
                days=Grid(7,7);grid.Controls.Add(days,0,1);RenderMonth();
                grid.Controls.Add(Tile("Открыть уведомления Windows",delegate{Act("windows_notifications",true);}),0,2);
                grid.Controls.Add(Tile("Настройки уведомлений Windows",delegate{Act("windows_notification_settings",true);}),0,3);
                grid.Controls.Add(Info("Уведомления приложений отображает Windows."),0,4);
            }
            void MoveMonth(int step)
            {
                var next=month.AddMonths(step);if(next.Year<1900||next.Year>2100)return;month=next;RenderMonth();
            }
            void RenderMonth()
            {
                if(days==null)return;days.SuspendLayout();
                foreach(Control c in days.Controls.Cast<Control>().ToArray()){days.Controls.Remove(c);c.Dispose();}
                monthTitle.Text=month.ToString("MMMM yyyy",CultureInfo.GetCultureInfo("ru-RU"));
                string[] week={"Пн","Вт","Ср","Чт","Пт","Сб","Вс"};
                for(int i=0;i<7;i++)days.Controls.Add(new Label{Text=week[i],ForeColor=Theme.Muted,Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleCenter,Margin=Padding.Empty},i,0);
                int offset=MondayOffset(month),count=DateTime.DaysInMonth(month.Year,month.Month);
                for(int i=0;i<42;i++)
                {
                    int d=i-offset+1;bool valid=d>=1&&d<=count;bool today=valid&&month.Year==DateTime.Today.Year&&month.Month==DateTime.Today.Month&&d==DateTime.Today.Day;
                    days.Controls.Add(new Label{Text=valid?d.ToString(CultureInfo.InvariantCulture):"",Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleCenter,Margin=new Padding(P(1)),BackColor=today?Accent:Theme.Card,ForeColor=today?Theme.Contrast(Accent):Theme.Text},i%7,1+i/7);
                }
                days.ResumeLayout(true);
            }
            internal static string[] SelfTest()
            {
                var errors=new List<string>();
                if(MondayOffset(new DateTime(2026,12,1))!=1||MondayOffset(new DateTime(2026,6,1))!=0||MondayOffset(new DateTime(2026,2,1))!=6)errors.Add("calendar Monday-first offset");
                if(DateTime.DaysInMonth(2028,2)!=29||DateTime.DaysInMonth(2026,2)!=28)errors.Add("calendar leap year");
                return errors.ToArray();
            }
            protected override void Dispose(bool disposing){if(disposing){closing=true;if(timer!=null){timer.Stop();timer.Dispose();}}base.Dispose(disposing);}
        }

        // Native custom controls share one visual language; standard white list scrollbars
        // and square edit borders are not used in the launcher or file workspace.
        static class ModernGlyphs
        {
            internal static void Draw(Graphics g, string icon, Rectangle r, Color ink)
            {
                if (r.Width < 2 || r.Height < 2) return;
                if (new[] { "search", "browser", "games", "settings", "start", "happ" }.Contains(icon)) { DockGlyphs.Draw(g,icon,r,ink,false); return; }
                var state=g.Save();
                try {
                    g.TranslateTransform(r.X,r.Y); g.ScaleTransform(r.Width/24f,r.Height/24f); g.SmoothingMode=SmoothingMode.AntiAlias;
                    using(var pen=new Pen(ink,1.7f)) using(var fill=new SolidBrush(Color.FromArgb(42,ink))) {
                        pen.StartCap=pen.EndCap=LineCap.Round; pen.LineJoin=LineJoin.Round;
                        switch(icon) {
                            case "folder":
                                using(var p=new GraphicsPath()) {
                                    p.AddLines(new[]{new PointF(3,19),new PointF(3,6),new PointF(9,6),new PointF(12,9),new PointF(21,9),new PointF(21,19)});p.CloseFigure();g.FillPath(fill,p);g.DrawPath(pen,p);
                                } break;
                            case "document": case "image": case "audio": case "archive":
                                using(var p=new GraphicsPath()) {
                                    p.AddLines(new[]{new PointF(6,3),new PointF(14,3),new PointF(19,8),new PointF(19,21),new PointF(6,21)});p.CloseFigure();g.FillPath(fill,p);g.DrawPath(pen,p);g.DrawLines(pen,new[]{new PointF(14,3),new PointF(14,8),new PointF(19,8)});
                                }
                                if(icon=="image"){g.DrawEllipse(pen,8,10,3,3);g.DrawLines(pen,new[]{new PointF(8,18),new PointF(12,14),new PointF(16,18)});}
                                else if(icon=="audio"){g.DrawLine(pen,13,11,13,17);g.DrawLine(pen,13,11,16,12);g.DrawEllipse(pen,9,16,4,3);}
                                else if(icon=="archive"){g.DrawLine(pen,11,10,11,16);g.DrawRectangle(pen,10,16,2,2);}
                                else {g.DrawLine(pen,9,12,16,12);g.DrawLine(pen,9,16,15,16);} break;
                            case "home": g.DrawLines(pen,new[]{new PointF(3,10),new PointF(12,3),new PointF(21,10)});g.DrawLines(pen,new[]{new PointF(5,9),new PointF(5,21),new PointF(10,21),new PointF(10,15),new PointF(14,15),new PointF(14,21),new PointF(19,21),new PointF(19,9)});break;
                            case "desktop": using(var p=Theme.Rounded(new Rectangle(3,4,18,13),2))g.DrawPath(pen,p);g.DrawLine(pen,12,17,12,21);g.DrawLine(pen,8,21,16,21);break;
                            case "drive":using(var p=Theme.Rounded(new Rectangle(3,5,18,14),3))g.DrawPath(pen,p);g.DrawLine(pen,3,14,21,14);g.FillEllipse(fill,16,16,2,2);g.DrawEllipse(pen,16,16,2,2);break;
                            case "downloads":g.DrawLine(pen,12,3,12,15);g.DrawLines(pen,new[]{new PointF(7,10),new PointF(12,15),new PointF(17,10)});g.DrawLines(pen,new[]{new PointF(4,17),new PointF(4,21),new PointF(20,21),new PointF(20,17)});break;
                            case "video":using(var p=Theme.Rounded(new Rectangle(3,5,18,14),3))g.DrawPath(pen,p);g.DrawPolygon(pen,new[]{new PointF(10,9),new PointF(15,12),new PointF(10,15)});break;
                            case "link": g.DrawLine(pen,5,19,19,5);g.DrawLines(pen,new[]{new PointF(11,5),new PointF(19,5),new PointF(19,13)});break;
                            case "back":g.DrawLines(pen,new[]{new PointF(13,5),new PointF(6,12),new PointF(13,19)});g.DrawLine(pen,6,12,20,12);break;
                            case "up":g.DrawLines(pen,new[]{new PointF(5,12),new PointF(12,5),new PointF(19,12)});g.DrawLine(pen,12,5,12,20);break;
                            case "forward":g.DrawLines(pen,new[]{new PointF(11,5),new PointF(18,12),new PointF(11,19)});g.DrawLine(pen,4,12,18,12);break;
                            case "close":g.DrawLine(pen,6,6,18,18);g.DrawLine(pen,18,6,6,18);break;
                            case "minimize":g.DrawLine(pen,6,12,18,12);break;
                            case "maximize":using(var p=Theme.Rounded(new Rectangle(6,6,12,12),2))g.DrawPath(pen,p);break;
                            case "restore":using(var p=Theme.Rounded(new Rectangle(4,8,12,12),2))g.DrawPath(pen,p);g.DrawLines(pen,new[]{new PointF(8,5),new PointF(19,5),new PointF(19,16)});break;
                            case "terminal":using(var p=Theme.Rounded(new Rectangle(3,5,18,14),3))g.DrawPath(pen,p);g.DrawLines(pen,new[]{new PointF(7,9),new PointF(10,12),new PointF(7,15)});g.DrawLine(pen,13,15,17,15);break;
                            case "app":using(var p=Theme.Rounded(new Rectangle(3,4,18,16),4))g.DrawPath(pen,p);g.DrawLine(pen,3,9,21,9);g.DrawLine(pen,7,6.5f,7.5f,6.5f);g.DrawLine(pen,10,6.5f,10.5f,6.5f);break;
                            default: g.DrawEllipse(pen,5,5,14,14);break;
                        }
                    }
                } finally { g.Restore(state); }
            }
        }
        sealed class SoftField : Panel
        {
            internal readonly TextBox Editor;
            readonly float scale; readonly string glyph; readonly Font ownedFont; readonly Color accent;
            [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="SendMessageW")] static extern IntPtr Cue(IntPtr hwnd,int message,IntPtr wp,string lp);
            internal SoftField(float scale,Color accent,string label,string glyph,string placeholder)
            {
                this.scale=scale;this.glyph=glyph;this.accent=accent;BackColor=Theme.Base;Margin=new Padding(Px(4,scale));AutoSize=false;Size=new Size(Px(160,scale),Px(44,scale));
                SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);
                ownedFont=new Font("Segoe UI",14f*scale,FontStyle.Regular,GraphicsUnit.Pixel);
                Editor=new TextBox{BorderStyle=BorderStyle.None,BackColor=Theme.Card,ForeColor=Theme.Text,Font=ownedFont,AccessibleName=label,TabStop=true};
                Controls.Add(Editor);Editor.GotFocus+=delegate{Invalidate();};Editor.LostFocus+=delegate{Invalidate();};
                Editor.HandleCreated+=delegate{if(!String.IsNullOrEmpty(placeholder))try{Cue(Editor.Handle,0x1501,new IntPtr(1),placeholder);}catch{}};
                MouseDown+=delegate{Editor.Focus();};
            }
            protected override void OnLayout(LayoutEventArgs e){base.OnLayout(e);if(Editor==null)return;int left=Px(String.IsNullOrEmpty(glyph)?14:40,scale),right=Px(12,scale);Editor.Bounds=new Rectangle(left,Math.Max(0,(Height-Editor.PreferredHeight)/2),Math.Max(1,Width-left-right),Editor.PreferredHeight);}
            protected override void OnPaint(PaintEventArgs e){var g=e.Graphics;g.Clear(Parent==null?Theme.Base:Parent.BackColor);if(Width<3||Height<3)return;g.SmoothingMode=SmoothingMode.AntiAlias;using(var path=Theme.Rounded(new Rectangle(1,1,Width-3,Height-3),Px(13,scale)))using(var b=new SolidBrush(Theme.Card))using(var p=new Pen(Editor!=null&&Editor.Focused?accent:Theme.Line)){g.FillPath(b,path);g.DrawPath(p,path);}if(!String.IsNullOrEmpty(glyph))ModernGlyphs.Draw(g,glyph,new Rectangle(Px(12,scale),(Height-Px(19,scale))/2,Px(19,scale),Px(19,scale)),Theme.Muted);}
            protected override void Dispose(bool disposing){base.Dispose(disposing);if(disposing&&ownedFont!=null)ownedFont.Dispose();}
        }
        sealed class SmoothList<T> : Control where T:class
        {
            readonly float scale; readonly Color accent; readonly int rowPx, headerPx;
            readonly Action<Graphics,T,Rectangle> paintRow; readonly Action<Graphics,Rectangle> paintHeader;
            readonly Func<T,string> describe; readonly Font emptyFont;
            readonly List<T> items=new List<T>();
            int selected=-1,first,hover=-1,dragY,dragFirst;bool dragging;
            internal event EventHandler SelectionChanged,ActivatedItem;
            internal string EmptyText="Нет элементов"; internal bool ActivateOnSingleClick, Flat;
            internal Func<T,bool> IsSelectable;
            internal SmoothList(float scale,Color accent,int row,int header,Action<Graphics,T,Rectangle> rowPainter,Action<Graphics,Rectangle> headerPainter,Func<T,string> describe)
            {
                this.scale=scale;this.accent=accent;rowPx=Px(row,scale);headerPx=header<=0?0:Px(header,scale);paintRow=rowPainter;paintHeader=headerPainter;this.describe=describe;
                emptyFont=new Font("Segoe UI",14f*scale,FontStyle.Regular,GraphicsUnit.Pixel);
                BackColor=Theme.Base;ForeColor=Theme.Text;TabStop=true;AccessibleRole=AccessibleRole.List;Cursor=Cursors.Default;
                SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw|ControlStyles.Selectable|ControlStyles.StandardClick|ControlStyles.StandardDoubleClick,true);
            }
            internal T SelectedItem{get{return selected>=0&&selected<items.Count?items[selected]:null;}}
            internal int Count{get{return items.Count;}}
            int Pad{get{return Px(9,scale);}}
            Rectangle Rows{get{return new Rectangle(Pad,Pad+headerPx,Math.Max(0,Width-Pad*2-Px(12,scale)),Math.Max(0,Height-Pad*2-headerPx));}}
            internal int Page{get{return ListPage(Rows.Height,rowPx);}}
            int MaxFirst{get{return ListMaxFirst(items.Count,Page);}}
            Rectangle Track{get{return new Rectangle(Math.Max(0,Width-Pad-Px(7,scale)),Rows.Y,Px(7,scale),Rows.Height);}}
            Rectangle Thumb{get{var t=Track;int h=Math.Min(t.Height,Math.Max(Px(24,scale),(int)((long)t.Height*Page/Math.Max(1,items.Count))));int y=t.Y+(MaxFirst==0?0:(int)((long)(t.Height-h)*first/MaxFirst));return new Rectangle(t.X,y,t.Width,h);}}
            bool Eligible(int i){return i>=0&&i<items.Count&&(IsSelectable==null||IsSelectable(items[i]));}
            internal void ReplaceItems(IEnumerable<T> source,bool chooseFirst=false){items.Clear();if(source!=null)items.AddRange(source);first=0;hover=-1;selected=chooseFirst?FindSelectable(items.Count,0,1,Eligible):-1;Changed();}
            void Changed(){AccessibleDescription=SelectedItem==null?items.Count+" элементов":describe(SelectedItem);Invalidate();var h=SelectionChanged;if(h!=null)h(this,EventArgs.Empty);}
            void SetFirst(int value){int next=Math.Max(0,Math.Min(MaxFirst,value));if(first!=next){first=next;hover=-1;Invalidate();}}
            internal void SelectIndex(int value){int next=FindSelectable(items.Count,value,1,Eligible);if(next<0)next=FindSelectable(items.Count,value,-1,Eligible);ApplySelection(next);}
            void SelectDirectional(int value,int step){int next=FindSelectable(items.Count,value,step,Eligible);if(next>=0)ApplySelection(next);}
            void ApplySelection(int next){if(next>=0){if(next<first)SetFirst(next);else if(next>=first+Page)SetFirst(next-Page+1);}if(next!=selected){selected=next;Changed();}}
            internal void ClearSelection(){if(selected!=-1){selected=-1;Changed();}}
            internal void ActivateSelection(){if(!Eligible(selected)||SelectedItem==null)return;var h=ActivatedItem;if(h!=null)h(this,EventArgs.Empty);}
            int Hit(Point p){var rows=Rows;if(!rows.Contains(p))return -1;int hit=ListHit(p.Y-rows.Y,rowPx,Page,first,items.Count);return Eligible(hit)?hit:-1;}
            protected override void OnResize(EventArgs e){base.OnResize(e);if(items==null||rowPx==0)return;SetFirst(first);if(selected>=0)SelectIndex(selected);}
            protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);if(e.Button!=MouseButtons.Left)return;Focus();if(MaxFirst>0&&Track.Contains(e.Location)){if(Thumb.Contains(e.Location)){dragging=true;dragY=e.Y;dragFirst=first;Capture=true;}else SetFirst(first+(e.Y<Thumb.Y?-Page:Page));return;}int hit=Hit(e.Location);if(hit>=0)SelectIndex(hit);}
            protected override void OnMouseMove(MouseEventArgs e){base.OnMouseMove(e);if(dragging){int travel=Track.Height-Thumb.Height;if(travel>0)SetFirst(dragFirst+(int)Math.Round((e.Y-dragY)*(double)MaxFirst/travel));return;}int h=Hit(e.Location);if(h!=hover){hover=h;Invalidate();}}
            protected override void OnMouseUp(MouseEventArgs e){bool wasDragging=dragging;base.OnMouseUp(e);if(wasDragging){dragging=false;Capture=false;return;}if(ActivateOnSingleClick&&e.Button==MouseButtons.Left&&Hit(e.Location)>=0&&Hit(e.Location)==selected)ActivateSelection();}
            protected override void OnMouseCaptureChanged(EventArgs e){base.OnMouseCaptureChanged(e);if(!Capture)dragging=false;}
            protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);hover=-1;Invalidate();}
            protected override void OnMouseDoubleClick(MouseEventArgs e){base.OnMouseDoubleClick(e);if(!ActivateOnSingleClick&&e.Button==MouseButtons.Left&&Hit(e.Location)>=0){SelectIndex(Hit(e.Location));ActivateSelection();}}
            protected override void OnMouseWheel(MouseEventArgs e){base.OnMouseWheel(e);if(e.Delta==0)return;int lines=SystemInformation.MouseWheelScrollLines;if(lines==0)return;if(lines<0)lines=Page;SetFirst(first-Math.Sign(e.Delta)*Math.Max(1,Math.Abs(e.Delta)/120)*lines);}
            protected override bool IsInputKey(Keys keyData){switch(keyData&Keys.KeyCode){case Keys.Up:case Keys.Down:case Keys.PageUp:case Keys.PageDown:case Keys.Home:case Keys.End:case Keys.Enter:case Keys.Back:return true;}return base.IsInputKey(keyData);}
            protected override void OnKeyDown(KeyEventArgs e){base.OnKeyDown(e);if(e.Handled)return;int n=selected<0?0:selected;switch(e.KeyCode){case Keys.Up:SelectDirectional(n-1,-1);break;case Keys.Down:SelectDirectional(selected<0?0:n+1,1);break;case Keys.PageUp:SelectDirectional(n-Page,-1);break;case Keys.PageDown:SelectDirectional(n+Page,1);break;case Keys.Home:SelectDirectional(0,1);break;case Keys.End:SelectDirectional(items.Count-1,-1);break;case Keys.Enter:ActivateSelection();break;default:return;}e.Handled=true;e.SuppressKeyPress=true;}
            protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
            protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
            protected override void OnPaint(PaintEventArgs e){var g=e.Graphics;g.Clear(Parent==null?Theme.Base:Parent.BackColor);if(Width<3||Height<3)return;g.SmoothingMode=SmoothingMode.AntiAlias;using(var frame=Theme.Rounded(new Rectangle(1,1,Width-3,Height-3),Px(17,scale)))using(var b=new SolidBrush(Flat?Theme.Base:Theme.Card))using(var p=new Pen(Focused?accent:Theme.Line)){g.FillPath(b,frame);if(!Flat||Focused)g.DrawPath(p,frame);}
                var rows=Rows;if(rows.Width<=0||rows.Height<=0)return;
                if(paintHeader!=null&&headerPx>0){paintHeader(g,new Rectangle(rows.X,Pad,rows.Width,headerPx));using(var p=new Pen(Theme.Line))g.DrawLine(p,rows.Left,rows.Top-1,rows.Right,rows.Top-1);}
                var state=g.Save();try{g.SetClip(rows);if(items.Count==0){TextRenderer.DrawText(g,EmptyText,emptyFont,rows,Theme.Muted,TextFormatFlags.PreserveGraphicsClipping|TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis);}
                    for(int i=0;i<Page&&first+i<items.Count;i++){int index=first+i;var r=new Rectangle(rows.X,rows.Y+i*rowPx,rows.Width,rowPx);if(index==selected||index==hover){var inset=new Rectangle(r.X,r.Y+Px(2,scale),r.Width,Math.Max(1,r.Height-Px(4,scale)));using(var path=Theme.Rounded(inset,Px(10,scale)))using(var b=new SolidBrush(index==selected?Theme.Hover:Color.FromArgb(35,48,64)))g.FillPath(b,path);if(index==selected){using(var b=new SolidBrush(accent))using(var p=Theme.Rounded(new Rectangle(r.X+1,r.Y+Px(7,scale),Px(3,scale),Math.Max(1,r.Height-Px(14,scale))),Px(2,scale)))g.FillPath(b,p);}}paintRow(g,items[index],r);}
                }finally{g.Restore(state);}if(MaxFirst>0&&Track.Height>0){using(var p=Theme.Rounded(Track,Px(4,scale)))using(var b=new SolidBrush(Theme.Base))g.FillPath(b,p);if(Thumb.Height>0)using(var p=Theme.Rounded(Thumb,Px(4,scale)))using(var b=new SolidBrush(Theme.Muted))g.FillPath(b,p);}
            }
            protected override void Dispose(bool disposing){base.Dispose(disposing);if(disposing&&emptyFont!=null)emptyFont.Dispose();}
        }

        sealed class AppItem
        {
            internal string Name, Path, Group, Glyph;
            internal Action QuickAction;
            public override string ToString() { return Name; }
        }

        static class LocalPaths
        {
            internal static bool IsLocal(string input, out string path)
            {
                path = null;
                try
                {
                    if (String.IsNullOrWhiteSpace(input)) return false;
                    string raw = input.Trim();
                    if (raw.Length < 3 || !Char.IsLetter(raw[0]) || raw[1] != ':' || (raw[2] != '\\' && raw[2] != '/')) return false;
                    string full = System.IO.Path.GetFullPath(raw);
                    string root = System.IO.Path.GetPathRoot(full);
                    var drive = new DriveInfo(root);
                    if (drive.DriveType == DriveType.Network || drive.DriveType == DriveType.Unknown || drive.DriveType == DriveType.NoRootDirectory) return false;
                    path = full; return true;
                }
                catch { return false; }
            }

            internal static bool NoReparse(string path)
            {
                // Prevent traversing a junction/symlink from a local path to a remote filesystem.
                try
                {
                    string root = System.IO.Path.GetPathRoot(path);
                    if (String.IsNullOrEmpty(root)) return false;
                    string current = root;
                    string tail = path.Substring(root.Length).TrimEnd('\\', '/');
                    foreach (string part in tail.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        current = System.IO.Path.Combine(current, part);
                        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
                    }
                    return true;
                }
                catch { return false; }
            }

            internal static bool TryShell(string path, bool shortcut, out string error)
            {
                error = "";
                try
                {
                    string safe;
                    if (!IsLocal(path, out safe) || !NoReparse(safe) || !File.Exists(safe))
                    { error = "Этот файл недоступен или не относится к локальному диску."; return false; }
                    string extension = System.IO.Path.GetExtension(safe);
                    if (shortcut)
                    {
                        if (!String.Equals(extension, ".lnk", StringComparison.OrdinalIgnoreCase) && !String.Equals(extension, ".appref-ms", StringComparison.OrdinalIgnoreCase))
                        { error = "Допускаются только ярлыки меню «Пуск»."; return false; }
                        if (!StartRoots().Any(root => IsChild(safe, root))) { error = "Ярлык вне каталога меню «Пуск»."; return false; }
                    }
                    else if (!OpenableDocument(extension))
                    {
                        error = "Этот тип не открывается напрямую. Используйте обычный Проводник Windows.";
                        return false;
                    }
                    Process.Start(new ProcessStartInfo(safe) { UseShellExecute = true });
                    return true;
                }
                catch (Exception ex) { error = ex.Message; return false; }
            }

            // Explicit known document/media extensions; no executable/scripts/URLs/shortcuts are launched by the file window.
            static readonly HashSet<string> Docs = new HashSet<string>(new[] {
                ".txt",".log",".md",".csv",".rtf",".pdf",".doc",".docx",".xls",".xlsx",".ppt",".pptx",".odt",".ods",".odp",
                ".png",".jpg",".jpeg",".webp",".bmp",".gif",".tif",".tiff",".ico",".heic",
                ".mp3",".wav",".flac",".ogg",".m4a",".aac",".mp4",".mkv",".avi",".mov",".wmv",
                ".zip",".7z",".rar"
            }, StringComparer.OrdinalIgnoreCase);
            internal static bool OpenableDocument(string ext) { return Docs.Contains(ext ?? ""); }

            internal static bool IsChild(string path, string root)
            {
                return path.StartsWith(root.TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase);
            }
            internal static string[] StartRoots()
            {
                var roots = new List<string>();
                foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
                {
                    string p;
                    if (IsLocal(Environment.GetFolderPath(folder), out p) && NoReparse(p) && Directory.Exists(p) && !roots.Contains(p, StringComparer.OrdinalIgnoreCase))
                        roots.Add(p);
                }
                return roots.ToArray();
            }
        }

        sealed class LauncherWindow : SurfaceDialog
        {
            readonly TextBox search;
            readonly SmoothList<AppItem> list;
            readonly Label status;
            readonly Font appFont,groupFont;
            readonly System.Windows.Forms.Timer outsideTimer;
            readonly List<AppItem> commands;
            readonly SurfaceButton initialAction;
            List<AppItem> all = new List<AppItem>();
            volatile bool closing; bool mouseWasDown,loaded;
            internal readonly bool SearchOnly;
            [DllImport("user32.dll")]static extern short GetAsyncKeyState(int key);
            static bool MousePressed(){return (GetAsyncKeyState(1)&0x8000)!=0||(GetAsyncKeyState(2)&0x8000)!=0;}

            public LauncherWindow(DesktopSurfaceManager m, Screen s,bool searchOnly)
                : base(m,s,searchOnly?"Поиск · приложения и действия":"Пуск · пространство",searchOnly?530:780,searchOnly?495:555)
            {
                SearchOnly=searchOnly;
                appFont=new Font("Segoe UI",15f*Dpi,FontStyle.Regular,GraphicsUnit.Pixel);
                groupFont=new Font("Segoe UI",12f*Dpi,FontStyle.Regular,GraphicsUnit.Pixel);
                commands=new List<AppItem>{
                    Quick("Файлы","folder",delegate{Manager.OpenFiles(Device);}),
                    Quick("Игры","games",delegate{Manager.Panel("/games");}),
                    Quick("Браузер","browser",delegate{Manager.Command("open_browser");}),
                    Quick("HAPP","happ",Manager.Happ),
                    Quick("Режимы","settings",delegate{Manager.OpenSettings(Device);}),
                    Quick("Обои","image",delegate{Manager.Wallpaper(Device);})
                };
                list=new SmoothList<AppItem>(Dpi,Accent,48,0,DrawApp,null,a=>a.Name){Dock=DockStyle.Fill,Margin=new Padding(P(3)),AccessibleName=searchOnly?"Результаты поиска":"Каталог приложений",EmptyText="Чтение ярлыков…",Flat=true};
                list.ActivatedItem+=delegate{OpenSelected();};
                status=Info("Чтение ярлыков…");
                var bottom=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,BackColor=Theme.Base,Margin=Padding.Empty};
                bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,P(112)));bottom.RowStyles.Add(new RowStyle(SizeType.Percent,100));
                var open=Btn("Открыть",OpenSelected);open.Dock=DockStyle.Fill;open.Primary=true;open.Enabled=false;list.SelectionChanged+=delegate{open.Enabled=list.SelectedItem!=null;};bottom.Controls.Add(status,0,0);bottom.Controls.Add(open,1,0);
                if(searchOnly)
                {
                    var grid=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,BackColor=Theme.Base,Margin=Padding.Empty};
                    grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));grid.RowStyles.Add(new RowStyle(SizeType.Absolute,P(56)));grid.RowStyles.Add(new RowStyle(SizeType.Absolute,P(30)));
                    grid.RowStyles.Add(new RowStyle(SizeType.Percent,100));grid.RowStyles.Add(new RowStyle(SizeType.Absolute,P(44)));
                    var field=new SoftField(Dpi,Accent,"Название приложения или действия","search","Введите название…"){Dock=DockStyle.Fill};
                    search=field.Editor;
                    var hint=Section("ПОИСК ПО ЯРЛЫКАМ И КОМАНДАМ");
                    grid.Controls.Add(field,0,0);grid.Controls.Add(hint,0,1);grid.Controls.Add(list,0,2);grid.Controls.Add(bottom,0,3);Content.Controls.Add(grid);
                    search.TextChanged+=delegate{Filter();};
                    search.KeyDown+=delegate(object sender,KeyEventArgs e){if(e.KeyCode==Keys.Down&&list.Count>0){list.Focus();if(list.SelectedItem==null)list.SelectIndex(0);e.Handled=true;e.SuppressKeyPress=true;}else if(e.KeyCode==Keys.Enter){if(search.Text.Trim().Length>0||list.SelectedItem!=null){if(list.Count>0&&list.SelectedItem==null)list.SelectIndex(0);OpenSelected();}e.Handled=true;e.SuppressKeyPress=true;}};
                }
                else
                {
                    bool wide=Width>=P(560);
                    bool compact=Height<P(445);
                    var shell=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=wide?2:1,RowCount=wide?1:2,BackColor=Theme.Base,Margin=Padding.Empty};
                    if(wide){shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,43));shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,57));shell.RowStyles.Add(new RowStyle(SizeType.Percent,100));}
                    else{shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));shell.RowStyles.Add(new RowStyle(SizeType.Absolute,P(compact?154:190)));shell.RowStyles.Add(new RowStyle(SizeType.Percent,100));}
                    var actionArea=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,BackColor=Theme.Base,Margin=new Padding(0,0,P(wide?12:0),0)};
                    actionArea.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));actionArea.RowStyles.Add(new RowStyle(SizeType.Absolute,P(28)));
                    actionArea.RowStyles.Add(new RowStyle(SizeType.Absolute,P(wide?42:25)));
                    actionArea.RowStyles.Add(new RowStyle(SizeType.Percent,100));
                    actionArea.RowStyles.Add(new RowStyle(SizeType.Absolute,P(wide?44:36)));
                    actionArea.Controls.Add(Section("РАБОЧЕЕ ПРОСТРАНСТВО"),0,0);
                    var scene=Info("Режим: "+ModeText(Manager.Pref(Device).mode));scene.Font=appFont;scene.ForeColor=Theme.Text;
                    scene.Padding=new Padding(P(5),0,0,0);actionArea.Controls.Add(scene,0,1);
                    var tiles=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=wide?2:3,RowCount=wide?3:2,BackColor=Theme.Base,Margin=Padding.Empty};
                    for(int i=0;i<tiles.ColumnCount;i++)tiles.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/tiles.ColumnCount));
                    for(int i=0;i<tiles.RowCount;i++)tiles.RowStyles.Add(new RowStyle(SizeType.Percent,100f/tiles.RowCount));
                    for(int i=0;i<commands.Count;i++)
                    {
                        var cmd=commands[i];var tile=Btn(cmd.Name,delegate{InvokeQuick(cmd);});tile.Glyph=cmd.Glyph;tile.GlyphWithText=true;tile.GlyphScale=Dpi;tile.Font=groupFont;tile.Dock=DockStyle.Fill;tile.Margin=new Padding(P(3));tile.TileStyle=wide&&!compact;
                        tiles.Controls.Add(tile,i%tiles.ColumnCount,i/tiles.ColumnCount);if(i==0)initialAction=tile;
                    }
                    actionArea.Controls.Add(tiles,0,2);
                    var searchButton=Btn("Найти приложение или действие",delegate{Close();Manager.OpenSearch(Device);});searchButton.Glyph="search";searchButton.GlyphWithText=true;searchButton.GlyphScale=Dpi;searchButton.Dock=DockStyle.Fill;searchButton.Subtle=true;
                    actionArea.Controls.Add(searchButton,0,3);
                    var apps=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=3,BackColor=Theme.Base,Margin=Padding.Empty};
                    apps.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));apps.RowStyles.Add(new RowStyle(SizeType.Absolute,P(28)));apps.RowStyles.Add(new RowStyle(SizeType.Percent,100));apps.RowStyles.Add(new RowStyle(SizeType.Absolute,P(44)));
                    apps.Controls.Add(Section("КАТАЛОГ ПРИЛОЖЕНИЙ"),0,0);apps.Controls.Add(list,0,1);apps.Controls.Add(bottom,0,2);
                    shell.Controls.Add(actionArea,0,0);shell.Controls.Add(apps,wide?1:0,wide?0:1);Content.Controls.Add(shell);
                }
                outsideTimer=new System.Windows.Forms.Timer{Interval=15};outsideTimer.Tick+=delegate{if(closing||!Visible)return;bool down=MousePressed();if(OutsidePress(down,mouseWasDown,Bounds.Contains(Cursor.Position),Manager.OnDock(Cursor.Position))){Close();return;}mouseWasDown=down;};
                FormClosed+=delegate{closing=true;outsideTimer.Stop();};
                Shown+=delegate{FocusInitial();mouseWasDown=MousePressed();outsideTimer.Start();Filter();ThreadPool.QueueUserWorkItem(delegate{LoadApps();});};
                Deactivate+=delegate{if(!closing&&IsHandleCreated)try{BeginInvoke((Action)delegate{if(!closing&&!ContainsFocus&&Visible&&!(MousePressed()&&Manager.OnDock(Cursor.Position)))Close();});}catch(InvalidOperationException){}};
            }
            Label Section(string text){return new Label{Text=text,Font=groupFont,ForeColor=Theme.Muted,TextAlign=ContentAlignment.MiddleLeft,Dock=DockStyle.Fill,Padding=new Padding(P(5),0,0,0)};}
            static AppItem Quick(string name,string glyph,Action action){return new AppItem{Name=name,Group=glyph=="settings"?"Действие · настройки монитора":"Действие · рабочее пространство",Glyph=glyph,QuickAction=action};}
            static string ModeText(string mode)
            {
                switch(mode){case "game":return "Игровой";case "design":return "Дизайн";case "work":return "Работа";case "media":return "Медиа";default:return "Рабочий стол";}
            }
            void InvokeQuick(AppItem item){if(item==null||item.QuickAction==null)return;Close();item.QuickAction();}
            internal void FocusInitial(){if(search!=null&&!search.IsDisposed)search.Focus();else if(initialAction!=null&&!initialAction.IsDisposed)initialAction.Focus();}
            static string AppGlyph(AppItem a){if(!String.IsNullOrEmpty(a.Glyph))return a.Glyph;string n=(a.Name??"").ToLowerInvariant();if(n.Contains("command")||n.Contains("powershell")||n.Contains("terminal"))return "terminal";if(n.Contains("explorer")||n.Contains("проводник"))return "folder";if(n.Contains("edge")||n.Contains("chrome")||n.Contains("firefox")||n.Contains("browser"))return "browser";if(n.Contains("control")||n.Contains("settings")||n.Contains("management"))return "settings";return "app";}
            void DrawApp(Graphics g,AppItem a,Rectangle r)
            {
                int size=P(35);var icon=new Rectangle(r.X+P(12),(r.Top+r.Bottom-size)/2,size,size);Color c=Theme.DefaultAccent;
                using(var b=new SolidBrush(Color.FromArgb(38,60,79)))g.FillEllipse(b,icon);
                int glyph=P(23);ModernGlyphs.Draw(g,AppGlyph(a),new Rectangle(icon.X+(size-glyph)/2,icon.Y+(size-glyph)/2,glyph,glyph),c);
                int x=r.X+P(59),w=Math.Max(1,r.Right-x-P(6));string group=String.IsNullOrWhiteSpace(a.Group)?"Приложение":a.Group;
                var flags=TextFormatFlags.PreserveGraphicsClipping|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.VerticalCenter;
                TextRenderer.DrawText(g,a.Name,appFont,new Rectangle(x,r.Y+P(3),w,P(24)),Theme.Text,flags);
                TextRenderer.DrawText(g,group,groupFont,new Rectangle(x,r.Y+P(25),w,P(18)),Theme.Muted,flags);
            }

            void LoadApps()
            {
                var items = new List<AppItem>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int visited = 0;
                foreach (string root in LocalPaths.StartRoots())
                {
                    var stack = new Stack<Tuple<string, int>>();
                    stack.Push(Tuple.Create(root, 0));
                    while (stack.Count > 0 && items.Count < 2400 && visited < 20000 && !closing)
                    {
                        var entry = stack.Pop();
                        try
                        {
                            foreach (string file in Directory.EnumerateFiles(entry.Item1))
                            {
                                if (closing || ++visited >= 20000 || items.Count >= 2400) break;
                                var ext = Path.GetExtension(file);
                                if ((!String.Equals(ext, ".lnk", StringComparison.OrdinalIgnoreCase) && !String.Equals(ext, ".appref-ms", StringComparison.OrdinalIgnoreCase)) || !LocalPaths.NoReparse(file) || !seen.Add(file)) continue;
                                string title = Path.GetFileNameWithoutExtension(file);
                                if (String.IsNullOrWhiteSpace(title)) continue;
                                items.Add(new AppItem { Name = title, Path = file, Group = Path.GetFileName(entry.Item1) ?? "" });
                            }
                            if (entry.Item2 < 8)
                                foreach (string d in Directory.EnumerateDirectories(entry.Item1))
                                {
                                    if (closing || ++visited >= 20000) break;
                                    if (LocalPaths.NoReparse(d)) stack.Push(Tuple.Create(d, entry.Item2 + 1));
                                }
                        }
                        catch { }
                    }
                    if (closing) return;
                }
                items = items.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                try
                {
                    if (!closing && !IsDisposed && IsHandleCreated) BeginInvoke((Action)delegate
                    {
                        if (closing || IsDisposed) return;
                        all = items;loaded=true;
                        Filter();
                    });
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }

            void Filter()
            {
                string q = search==null?"":search.Text.Trim();
                IEnumerable<AppItem> source=SearchOnly?(q.Length==0?commands.AsEnumerable():commands.Concat(all)):all.AsEnumerable();
                var view = source.Where(a => q.Length == 0 || (a.Name + " " + a.Group).IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0).ToArray();
                list.EmptyText=!loaded?"Чтение ярлыков…":q.Length==0?"Нет доступных приложений":"Ничего не найдено";
                list.ReplaceItems(view,SearchOnly&&q.Length>0);
                status.Text=SearchOnly?(q.Length==0?"Быстрые действия":view.Length+" результатов"+(!loaded?" · ищем…":"")):(loaded?view.Length+" приложений"+(all.Count>=2400?" · список ограничен":""):"Чтение ярлыков…");
            }
            void OpenSelected()
            {
                var selected = list.SelectedItem;
                if (selected == null) return;
                if(selected.QuickAction!=null){InvokeQuick(selected);return;}
                string error;
                if (LocalPaths.TryShell(selected.Path, true, out error)) Close();
                else status.Text=error;
            }
            protected override void Dispose(bool disposing) { if(disposing){closing=true;if(outsideTimer!=null){outsideTimer.Stop();outsideTimer.Dispose();}}base.Dispose(disposing);if(disposing){if(appFont!=null)appFont.Dispose();if(groupFont!=null)groupFont.Dispose();} }
        }

        sealed class FileItem
        {
            internal string Path, Name;
            internal long Length;
            internal DateTime Modified;
            internal bool Directory, Link;
        }

        sealed class ExplorerWindow : SurfaceDialog
        {
            readonly SmoothList<FileItem> entries;
            readonly TextBox address, filter;
            readonly Label status, detail;
            readonly SurfaceButton up, back;
            readonly Font fileFont,metaFont,headerFont;
            sealed class FolderLink {internal string Name,Path,Glyph;internal bool Group;internal int Depth;}
            readonly List<FolderLink> folders=new List<FolderLink>();
            readonly SmoothList<FolderLink> navigation;
            readonly Stack<string> history = new Stack<string>();
            List<FileItem> current = new List<FileItem>();
            string location;
            int revision;
            volatile bool closing;
            bool listing;

            public ExplorerWindow(DesktopSurfaceManager m, Screen s) : base(m, s, "Проводник", 1120, 700, true)
            {
                Name = "DesktopScenesFileBrowser"; Tag = "DesktopScenes.NativeFileExplorer";
                // Keep enough room for both edit fields. Small physical displays get two toolbar rows.
                bool narrow=Width<P(760);
                MinimumSize=new Size(Math.Min(Width,P(760)),MinimumSize.Height);
                fileFont=new Font("Segoe UI",14f*Dpi,FontStyle.Regular,GraphicsUnit.Pixel);
                metaFont=new Font("Segoe UI",13f*Dpi,FontStyle.Regular,GraphicsUnit.Pixel);
                headerFont=new Font("Segoe UI Semibold",13f*Dpi,FontStyle.Regular,GraphicsUnit.Pixel);
                var grid = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Base, ColumnCount = 2, RowCount = 3, Margin = Padding.Empty };
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, P(218)));
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, P(narrow?104:56)));
                grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, P(52)));
                var bar = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize=false, BackColor = Theme.Base, ColumnCount = 6, RowCount = narrow?2:1, Margin = new Padding(0,0,0,P(5)) };
                bar.RowStyles.Add(new RowStyle(SizeType.Percent,narrow?50:100));
                if(narrow)bar.RowStyles.Add(new RowStyle(SizeType.Percent,50));
                bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, P(46)));
                bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, P(46)));
                bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
                bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, P(44)));
                bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
                bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, P(122)));
                back = IconBtn("Назад","back",Back);back.Enabled=false;up=IconBtn("Вверх","up",Up);up.Enabled=false;
                var pathField=new SoftField(Dpi,Accent,"Путь к папке","folder",""){Dock=DockStyle.Fill};address=pathField.Editor;
                address.KeyDown += delegate(object sender, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { Navigate(address.Text, true); e.Handled = true; e.SuppressKeyPress = true; } };
                var go=IconBtn("Перейти","forward",delegate{Navigate(address.Text,true);});
                var filterField=new SoftField(Dpi,Accent,"Поиск в папке","search","Поиск в папке"){Dock=DockStyle.Fill};filter=filterField.Editor;filter.TextChanged+=delegate{RenderFiles();};
                var real=Btn("В Windows",OpenSystemExplorer);real.Dock=DockStyle.Fill;real.Subtle=true;real.AccessibleName="Открыть в системном проводнике";
                bar.Controls.Add(back,0,0);bar.Controls.Add(up,1,0);bar.Controls.Add(pathField,2,0);
                if(narrow){
                    bar.SetColumnSpan(pathField,3);bar.Controls.Add(go,5,0);
                    bar.Controls.Add(filterField,0,1);bar.SetColumnSpan(filterField,5);bar.Controls.Add(real,5,1);
                }else{bar.Controls.Add(go,3,0);bar.Controls.Add(filterField,4,0);bar.Controls.Add(real,5,0);}
                grid.Controls.Add(bar,0,0);grid.SetColumnSpan(bar,2);
                var side=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,BackColor=Theme.Base,Margin=new Padding(0,0,P(7),0)};
                side.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));side.RowStyles.Add(new RowStyle(SizeType.Absolute,P(35)));side.RowStyles.Add(new RowStyle(SizeType.Percent,100));
                side.Controls.Add(new Label{Text="РАСПОЛОЖЕНИЯ",Font=headerFont,ForeColor=Theme.Muted,Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,Padding=new Padding(P(8),0,0,0)},0,0);
                string home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                AddFolder("Главная",home,"home",0);
                AddGroup("БЫСТРЫЙ ДОСТУП");
                AddFolder("Рабочий стол",Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),"desktop",0);
                AddFolder("Загрузки",Path.Combine(home,"Downloads"),"downloads",0);
                AddFolder("Документы",Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),"document",0);
                AddFolder("Изображения",Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),"image",0);
                AddFolder("Музыка",Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),"audio",0);
                AddFolder("Видео",Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),"video",0);
                AddGroup("ЭТОТ КОМПЬЮТЕР");
                try{foreach(var drive in DriveInfo.GetDrives())if(drive.IsReady&&drive.DriveType!=DriveType.Network)AddFolder("Диск ("+drive.Name.TrimEnd('\\')+")",drive.RootDirectory.FullName,"drive",1);}catch{}
                navigation=new SmoothList<FolderLink>(Dpi,Accent,34,0,DrawFolder,null,f=>f.Name){Dock=DockStyle.Fill,Margin=Padding.Empty,Flat=true,ActivateOnSingleClick=true,AccessibleName="Расположения",IsSelectable=f=>!f.Group};
                navigation.ReplaceItems(folders);
                navigation.ActivatedItem+=delegate{var f=navigation.SelectedItem;if(f!=null&&!f.Group)Navigate(f.Path,true);};
                side.Controls.Add(navigation,0,1);grid.Controls.Add(side,0,1);
                entries=new SmoothList<FileItem>(Dpi,Accent,36,39,DrawFile,DrawHeader,f=>f.Name){Dock=DockStyle.Fill,Margin=new Padding(0),AccessibleName="Файлы и папки"};
                entries.ActivatedItem+=delegate{OpenItem();};
                entries.KeyDown+=delegate(object sender,KeyEventArgs e){if(e.KeyCode==Keys.Back){Up();e.Handled=true;e.SuppressKeyPress=true;}};
                grid.Controls.Add(entries,1,1);
                var lower = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = Theme.Base, Margin = Padding.Empty };
                lower.RowStyles.Add(new RowStyle(SizeType.Percent,100));lower.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, P(218))); lower.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); lower.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, P(135)));
                status=Info("Получение папки…");detail=Info("Выберите файл");
                var open=Btn("Открыть",OpenItem);open.Primary=true;open.Dock=DockStyle.Fill;open.Enabled=false;entries.SelectionChanged+=delegate{Describe();open.Enabled=!listing&&entries.SelectedItem!=null;};
                lower.Controls.Add(status,0,0);lower.Controls.Add(detail,1,0);lower.Controls.Add(open,2,0);grid.Controls.Add(lower,0,2);grid.SetColumnSpan(lower,2);Content.Controls.Add(grid);
                Shown+=delegate{Navigate(home,false);}; FormClosed+=delegate{closing=true;Interlocked.Increment(ref revision);};
            }
            void AddGroup(string label){folders.Add(new FolderLink{Name=label,Group=true});}
            void AddFolder(string label,string path,string glyph,int depth)
            {
                string local;if(LocalPaths.IsLocal(path,out local)&&Directory.Exists(local))folders.Add(new FolderLink{Name=label,Path=local,Glyph=glyph,Depth=depth});
            }
            void DrawFolder(Graphics g,FolderLink f,Rectangle r)
            {
                if(f.Group)
                {
                    using(var pen=new Pen(Theme.Line))g.DrawLine(pen,r.X+P(4),r.Top+P(2),r.Right-P(4),r.Top+P(2));
                    DrawText(g,f.Name,headerFont,new Rectangle(r.X+P(6),r.Y+P(4),Math.Max(1,r.Width-P(10)),Math.Max(1,r.Height-P(4))),Theme.Muted);return;
                }
                int left=r.X+P(7+f.Depth*9),size=P(20);
                Color ink=f.Glyph=="drive"||f.Glyph=="desktop"?Theme.DefaultAccent:f.Glyph=="home"?Accent:Color.FromArgb(230,194,132);
                ModernGlyphs.Draw(g,f.Glyph,new Rectangle(left,(r.Top+r.Bottom-size)/2,size,size),ink);
                int x=left+P(26);DrawText(g,f.Name,fileFont,new Rectangle(x,r.Y,Math.Max(1,r.Right-x-P(3)),r.Height),Theme.Text);
            }
            int[] Columns(int width)
            {
                if(width>=P(650)) {int type=P(105),size=P(94),date=P(164);return new[]{width-type-size-date,type,size,date};}
                if(width>=P(410)) {int type=P(100),size=P(86);return new[]{width-type-size,type,size,0};}
                return new[]{width,0,0,0};
            }
            void DrawText(Graphics g,string text,Font font,Rectangle r,Color color){if(r.Width>1&&r.Height>1)TextRenderer.DrawText(g,text??"",font,r,color,TextFormatFlags.PreserveGraphicsClipping|TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.VerticalCenter);}
            void DrawHeader(Graphics g,Rectangle r)
            {
                string[] titles={"Имя","Тип","Размер","Изменено"};int[] widths=Columns(r.Width);int x=r.X;
                for(int i=0;i<widths.Length;i++){if(widths[i]>0)DrawText(g,titles[i],headerFont,new Rectangle(x+P(i==0?14:7),r.Y,Math.Max(1,widths[i]-P(i==0?20:14)),r.Height),Theme.Muted);x+=widths[i];}
            }
            static string FileGlyph(FileItem f){if(f.Link)return "link";if(f.Directory)return "folder";string ext=Path.GetExtension(f.Name??"").ToLowerInvariant();if(new[]{".jpg",".jpeg",".png",".webp",".gif",".bmp"}.Contains(ext))return "image";if(new[]{".mp3",".wav",".flac",".ogg"}.Contains(ext))return "audio";if(new[]{".zip",".rar",".7z"}.Contains(ext))return "archive";return "document";}
            static Color FileInk(string glyph){return glyph=="folder"?Color.FromArgb(230,194,132):glyph=="image"?Color.FromArgb(185,164,241):glyph=="audio"?Color.FromArgb(141,205,224):glyph=="link"?Theme.Muted:Theme.DefaultAccent;}
            void DrawFile(Graphics g,FileItem f,Rectangle r)
            {
                string glyph=FileGlyph(f),type=f.Link?"Ссылка":f.Directory?"Папка":Path.GetExtension(f.Name??"").TrimStart('.').ToUpperInvariant();if(String.IsNullOrEmpty(type))type="Файл";
                int size=P(22),offset=P(42);ModernGlyphs.Draw(g,glyph,new Rectangle(r.X+P(12),(r.Top+r.Bottom-size)/2,size,size),FileInk(glyph));
                string[] values={f.Name,type,f.Directory||f.Link?"—":SizeText(f.Length),f.Modified==DateTime.MinValue?"—":f.Modified.ToString("dd.MM.yyyy HH:mm",CultureInfo.InvariantCulture)};
                int[] widths=Columns(r.Width);int x=r.X;for(int i=0;i<widths.Length;i++){if(widths[i]>0){int inset=i==0?offset:P(7);DrawText(g,values[i],i==0?fileFont:metaFont,new Rectangle(x+inset,r.Y,Math.Max(1,widths[i]-inset-P(7)),r.Height),i==0?Theme.Text:Theme.Muted);}x+=widths[i];}
            }

            void Navigate(string input, bool remember)
            {
                string full;
                if (!LocalPaths.IsLocal(input, out full)) { Notice("Файлы", "Допускаются только абсолютные пути на локальных дисках."); return; }
                if (!LocalPaths.NoReparse(full) || !Directory.Exists(full)) { Notice("Файлы", "Папка недоступна или является ссылкой. Откройте её в системном Проводнике."); return; }
                if (remember && location != null && !String.Equals(location, full, StringComparison.OrdinalIgnoreCase))
                    history.Push(location);
                location = full;
                address.Text = full; filter.Text = "";
                back.Enabled = history.Count > 0;
                try { up.Enabled = Directory.GetParent(full) != null; } catch { up.Enabled = false; }
                listing = true; current.Clear(); entries.EmptyText="Чтение папки…"; entries.ReplaceItems(null); detail.Text="Чтение папки…";status.Text="Загрузка";int selectedFolder=folders.FindIndex(f=>String.Equals(f.Path,full,StringComparison.OrdinalIgnoreCase));if(selectedFolder<0)navigation.ClearSelection();else navigation.SelectIndex(selectedFolder);
                int request = Interlocked.Increment(ref revision);
                ThreadPool.QueueUserWorkItem(delegate { LoadFolder(full, request); });
            }

            void LoadFolder(string path, int request)
            {
                var items = new List<FileItem>();
                string error = null; bool capped = false; int scanned = 0;
                try
                {
                    foreach (string file in Directory.EnumerateFileSystemEntries(path))
                    {
                        if (closing || request != Interlocked.CompareExchange(ref revision, 0, 0)) return;
                        if (++scanned > 2500) { capped = true; break; }
                        try
                        {
                            FileAttributes attrs = File.GetAttributes(file);
                            bool dir = (attrs & FileAttributes.Directory) != 0;
                            bool link = (attrs & FileAttributes.ReparsePoint) != 0;
                            long length = 0; DateTime modified = DateTime.MinValue;
                            if (!link) { modified = File.GetLastWriteTime(file); if (!dir) length = new FileInfo(file).Length; }
                            items.Add(new FileItem { Path = file, Name = Path.GetFileName(file), Directory = dir, Link = link, Length = length, Modified = modified });
                        }
                        catch { }
                    }
                }
                catch (Exception ex) { error = ex.Message; }
                items = SortFiles(items);
                try
                {
                    if (!closing && IsHandleCreated && !IsDisposed) BeginInvoke((Action)delegate
                    {
                        if (closing || request != revision || IsDisposed) return;
                        current = items; listing = false; RenderFiles();
                        if (error != null) detail.Text = "Не удалось прочитать папку: " + error;
                        else if (capped) detail.Text = "Показано до 2500 элементов. Откройте системный Проводник для полного списка.";
                        else detail.Text = "Открытие по двойному щелчку · без удаления и изменения.";
                    });
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }

            static string SizeText(long bytes)
            {
                if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " Б";
                if (bytes < 1024 * 1024) return (bytes / 1024d).ToString("0.0", CultureInfo.CurrentCulture) + " КБ";
                if (bytes < 1024L * 1024L * 1024L) return (bytes / 1048576d).ToString("0.0", CultureInfo.CurrentCulture) + " МБ";
                return (bytes / 1073741824d).ToString("0.0", CultureInfo.CurrentCulture) + " ГБ";
            }

            void RenderFiles()
            {
                if (entries == null || listing) return;
                string q = filter.Text.Trim();
                var items = current.Where(x => q.Length == 0 || x.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0).ToArray();
                entries.EmptyText=q.Length==0?"В этой папке пока нет файлов":"Ничего не найдено";entries.ReplaceItems(items);
                status.Text = items.Length + " элементов";
            }

            FileItem Selected { get { return entries.SelectedItem; } }
            void Describe()
            {
                var f = Selected;
                detail.Text = f == null ? "Выберите файл" : f.Name + (f.Link ? " · ссылка" : f.Directory ? " · папка" : " · " + SizeText(f.Length))+(f.Modified==DateTime.MinValue?"":" · "+f.Modified.ToString("dd.MM.yyyy HH:mm",CultureInfo.InvariantCulture));
            }
            void OpenItem()
            {
                var f = Selected;
                if (f == null) return;
                if (f.Link) { Notice("Файлы", "Ссылки открываются только в обычном Проводнике Windows."); return; }
                if (f.Directory) { Navigate(f.Path, true); return; }
                string error;
                if (!LocalPaths.TryShell(f.Path, false, out error)) Notice("Файлы", error);
            }

            void Back()
            {
                if (history.Count == 0) return;
                Navigate(history.Pop(), false);
                back.Enabled = history.Count > 0;
            }
            void Up()
            {
                if (String.IsNullOrEmpty(location)) return;
                try { var parent = Directory.GetParent(location); if (parent != null) Navigate(parent.FullName, true); }
                catch { }
            }
            void OpenSystemExplorer()
            {
                if (String.IsNullOrEmpty(location)) { Manager.Command("open_explorer"); return; }
                try
                {
                    string safe;
                    if (LocalPaths.IsLocal(location, out safe) && LocalPaths.NoReparse(safe) && Directory.Exists(safe))
                        Process.Start(new ProcessStartInfo(safe) { UseShellExecute = true });
                    else Manager.Command("open_explorer");
                }
                catch { Manager.Command("open_explorer"); }
            }
            protected override void Dispose(bool disposing)
            {
                if (disposing) { closing = true; Interlocked.Increment(ref revision); }
                base.Dispose(disposing); if(disposing){if(fileFont!=null)fileFont.Dispose();if(metaFont!=null)metaFont.Dispose();if(headerFont!=null)headerFont.Dispose();}
            }
        }

        sealed class SettingsWindow : SurfaceDialog
        {
            readonly ComboBox mode;
            readonly CheckBox dock, snow, widgets;
            readonly SurfaceButton color,taskbar;
            readonly Label wallpaperText;
            readonly DesktopMonitorPrefs initial;
            Color selected;
            static readonly string[] Modes = { "desktop", "game", "design", "work", "media" };
            static readonly string[] ModeNames = { "Рабочий стол", "Игровой (скрыть панель)", "Дизайн", "Работа", "Медиа" };
            public SettingsWindow(DesktopSurfaceManager m, Screen s) : base(m, s, "Настройки · " + s.DeviceName, 650, 625)
            {
                var p = m.Pref(Device);
                initial = p;
                selected = Theme.Accent(p.accent);
                var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 12, BackColor = Theme.Base, Margin = Padding.Empty, AutoScroll = true };
                foreach (int row in new[] { 30, 44, 40, 40, 40, 48, 48, 38, 44, 44, 38 }) grid.RowStyles.Add(new RowStyle(SizeType.Absolute, P(row)));
                grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                grid.Controls.Add(Info("Независимые параметры этого монитора"), 0, 0);
                mode = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Theme.Card, ForeColor = Theme.Text, Font = Theme.Body, FlatStyle = FlatStyle.Flat, Margin = new Padding(P(3), P(6), P(3), P(6)), AccessibleName = "Режим монитора" };
                mode.Items.AddRange(ModeNames);
                int index = Array.IndexOf(Modes, p.mode); mode.SelectedIndex = index >= 0 ? index : 0;
                grid.Controls.Add(mode, 0, 1);
                dock = Check("Показывать нижнюю панель", p.dock); snow = Check("Падающий снег в Windows (сохраните настройки)", p.snow); widgets = Check("Виджет заряда в панели", p.widgets);
                grid.Controls.Add(dock, 0, 2); grid.Controls.Add(snow, 0, 3); grid.Controls.Add(widgets, 0, 4);
                color = Btn("Цвет акцента · " + Theme.Hex(selected), ChooseColor); color.AccentColor = selected; color.Primary = true; color.Dock = DockStyle.Fill;
                grid.Controls.Add(color, 0, 5);
                var wall = Btn("Выбрать обои монитора", delegate { Manager.Wallpaper(Device); wallpaperText.Text = WallpaperText(); }); wall.Dock = DockStyle.Fill;
                grid.Controls.Add(wall, 0, 6);
                wallpaperText = Info(WallpaperText());
                grid.Controls.Add(wallpaperText, 0, 7);
                var actions = ButtonsRow();
                AddButton(actions, "Открыть панель", delegate { Manager.Panel("/settings"); }, 150);
                AddButton(actions, "HAPP", Manager.Happ, 90);
                AddButton(actions, "Сеть", delegate { Manager.Command("network"); }, 90);
                grid.Controls.Add(actions, 0, 8);
                taskbar=Btn(TaskbarLabel(),delegate{Manager.Command("toggle_taskbar");taskbar.Text=TaskbarLabel();taskbar.AccessibleName=taskbar.Text;taskbar.Invalidate();});taskbar.Dock=DockStyle.Fill;
                grid.Controls.Add(taskbar,0,9);
                var exit=Btn("Выйти из оболочки",delegate{if(!Manager.Command("exit_surface"))Notice("Рабочее пространство","Выход недоступен. Используйте значок в трее Windows.");});exit.Dock=DockStyle.Fill;exit.Subtle=true;
                grid.Controls.Add(exit,0,10);
                var save = Btn("Сохранить настройки", Apply); save.Primary = true; save.Dock = DockStyle.Fill; save.Height = P(42);
                grid.Controls.Add(save, 0, 11);
                Content.Controls.Add(grid);
            }

            static string TaskbarLabel(){return "Штатная панель: скрыть / вернуть (Ctrl+Alt+Shift+F11)";}
            CheckBox Check(string text, bool value)
            {
                return new CheckBox { Text = text, Checked = value, Dock = DockStyle.Fill, BackColor = Theme.Base, ForeColor = Theme.Text, Font = Theme.Body, Padding = new Padding(P(5), 0, 0, 0), AccessibleName = text };
            }
            string WallpaperText()
            {
                var current = Manager.Pref(Device);
                if (String.IsNullOrWhiteSpace(current.wallpaper)) return "Обои выбираются через Windows.";
                try { return "Текущие: " + Path.GetFileName(current.wallpaper); } catch { return "Обои настроены."; }
            }
            void ChooseColor()
            {
                using (var dialog = new ColorDialog { Color = selected, FullOpen = true })
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                    {
                        selected = dialog.Color; color.AccentColor = selected; color.Text = "Цвет акцента · " + Theme.Hex(selected); color.Invalidate();
                    }
            }
            void Apply()
            {
                try
                {
                    // Get a fresh copy so a recently chosen wallpaper is not overwritten.
                    var last = Manager.Pref(Device);
                    if (initial.mode != last.mode || initial.dock != last.dock || initial.snow != last.snow ||
                        initial.widgets != last.widgets || !String.Equals(initial.accent, last.accent, StringComparison.OrdinalIgnoreCase))
                    {
                        Notice("Настройки", "Настройки этого монитора были изменены из другой панели. Закройте окно и откройте его заново, чтобы получить актуальные значения.");
                        return;
                    }
                    var p = new DesktopMonitorPrefs { device = Device, mode = Modes[Math.Max(0, mode.SelectedIndex)], dock = dock.Checked, snow = snow.Checked, widgets = widgets.Checked, accent = Theme.Hex(selected), wallpaper = last.wallpaper, revision = last.revision };
                    Manager.Save(Device, p);
                    Close();
                }
                catch (Exception ex) { Notice("Настройки", "Не удалось сохранить: " + ex.Message); }
            }
        }
    }
}
