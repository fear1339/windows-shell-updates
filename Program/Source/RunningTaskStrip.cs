using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace DesktopScenes
{
    // Task list is a separate control; never modifies Explorer or global keyboard settings.
    internal sealed class RunningTaskStrip : Panel
    {
        sealed class WindowItem
        {
            public IntPtr Handle; public uint Pid; public string Title, Device, Path, Key;
        }
        sealed class Group
        {
            public string Key, Path, Title;
            public readonly List<WindowItem> Windows = new List<WindowItem>();
        }
        readonly string device, pinsPath;
        readonly List<string> pins = new List<string>();
        readonly Dictionary<string,Group> groups = new Dictionary<string,Group>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string,Image> icons = new Dictionary<string,Image>(StringComparer.OrdinalIgnoreCase);
        readonly ToolTip tips = new ToolTip();
        readonly List<TaskButton> buttons = new List<TaskButton>();
        readonly Color surface = Color.FromArgb(18,25,34);
        Color accent = Color.FromArgb(141,183,255);
        float scale = 1;
        string layoutKey;
        bool rebuilding;
        ContextMenuStrip openMenu;
        readonly System.Windows.Forms.Timer hoverTimer=new System.Windows.Forms.Timer{Interval=100};
        TaskbarPreview preview;
        string hoverKey,previewKey;
        DateTime hoverSince,leaveSince;
        static List<WindowItem> cached = new List<WindowItem>();
        static DateTime lastScan = DateTime.MinValue;
        static readonly object scanGate=new object();
        static bool scanning;

        public RunningTaskStrip(string device)
        {
            this.device = device;
            DoubleBuffered = true; BackColor = surface;
            AccessibleName = "Запущенные и закреплённые приложения";
            string safe = String.Concat(device.Select(c=>Char.IsLetterOrDigit(c)?c:'_'));
            pinsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DesktopScenes","TaskbarPins",safe+".txt");
            try { if(File.Exists(pinsPath)) pins.AddRange(File.ReadAllLines(pinsPath).Where(ValidPin).Distinct(StringComparer.OrdinalIgnoreCase).Take(64)); } catch {}
            tips.InitialDelay=350; tips.AutoPopDelay=5000;
            hoverTimer.Tick+=delegate{HoverTick();};hoverTimer.Start();
        }
        static bool ValidPin(string p)
        {
            try { return !String.IsNullOrWhiteSpace(p)&&p.Length<2048&&p.Length>=4&&Char.IsLetter(p[0])&&p[1]==':'&&(p[2]=='\\'||p[2]=='/')&&p.IndexOf(':',2)<0&&!p.Any(Char.IsControl)&&String.Equals(Path.GetExtension(p),".exe",StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }
        bool IsPinned(string p) { return pins.Any(x=>String.Equals(x,p,StringComparison.OrdinalIgnoreCase)); }
        void ChangePin(string path,bool add)
        {
            if(!ValidPin(path)) return;
            var next=pins.Where(x=>!String.Equals(x,path,StringComparison.OrdinalIgnoreCase)).ToList();
            if(add) { if(next.Count>=64) return; next.Add(path); }
            string tmp=pinsPath+".new";
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(pinsPath));
                File.WriteAllLines(tmp,next.ToArray());
                if(File.Exists(pinsPath)) File.Replace(tmp,pinsPath,null); else File.Move(tmp,pinsPath);
                pins.Clear(); pins.AddRange(next); layoutKey=null; RefreshTasks();
            } catch(Exception e) { MessageBox.Show("Не удалось сохранить закрепление: "+e.Message,"Панель задач"); }
            finally { try { if(File.Exists(tmp))File.Delete(tmp); } catch {} }
        }
        void ChoosePin()
        {
            using(var f=new OpenFileDialog{Title="Закрепить приложение",Filter="Программы (*.exe)|*.exe",CheckFileExists=true,Multiselect=false})
                if(f.ShowDialog()==DialogResult.OK) ChangePin(f.FileName,true);
        }
        public void SetStyle(float dpi,Color color)
        { if(scale!=dpi||accent!=color){scale=dpi;accent=color;layoutKey=null;} }
        int P(int n){return Math.Max(1,(int)Math.Round(n*scale));}

        public void RefreshTasks()
        {
            if(IsDisposed||rebuilding) return;
            List<WindowItem> sample;
            lock(scanGate)
            {
                sample=cached;
                if(!scanning&&(DateTime.UtcNow-lastScan).TotalMilliseconds>=750)
                {
                    scanning=true;lastScan=DateTime.UtcNow;
                    System.Threading.ThreadPool.QueueUserWorkItem(delegate{
                        try {var next=Scan();lock(scanGate)cached=next;}catch{}
                        finally{lock(scanGate)scanning=false;}
                    });
                }
            }
            groups.Clear();
            foreach(string path in pins) groups[path]=new Group{Key=path,Path=path,Title=Path.GetFileNameWithoutExtension(path)};
            foreach(var w in sample.Where(x=>String.Equals(x.Device,device,StringComparison.OrdinalIgnoreCase)))
            {
                Group g;
                if(!groups.TryGetValue(w.Key,out g)) groups[w.Key]=g=new Group{Key=w.Key,Path=w.Path,Title=String.IsNullOrEmpty(w.Path)?w.Title:Path.GetFileNameWithoutExtension(w.Path)};
                g.Windows.Add(w);
            }
            var ordered=pins.Where(groups.ContainsKey).Concat(groups.Keys.Where(k=>!IsPinned(k)).OrderBy(k=>groups[k].Title,StringComparer.CurrentCultureIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            IntPtr fg=GetForegroundWindow();
            int slots=Math.Max(0,ClientSize.Width/P(43));
            int visible=Math.Min(ordered.Count,Math.Max(0,slots-1));
            string key=ClientSize.Width+"|"+ClientSize.Height+"|"+scale+"|"+accent.ToArgb()+"|"+String.Join("|",ordered.Take(visible).ToArray())+"|"+ordered.Count;
            if(key!=layoutKey && openMenu==null)
            {
                ClosePreview();layoutKey=key; rebuilding=true;
                SuspendLayout();
                try {
                    foreach(var b in buttons){Controls.Remove(b);b.Dispose();}
                    buttons.Clear();
                    int x=0;
                    for(int i=0;i<visible;i++)
                    {
                        string id=ordered[i]; var b=AddButton(id,x,P(43)); x+=P(43);
                        b.Click+=delegate { ClickGroup(id,b); };
                        b.MouseUp+=delegate(object sender,MouseEventArgs e){if(e.Button==MouseButtons.Right)ShowGroup(id,b);};
                    }
                    if(slots>0) {
                        var more=AddButton(null,x,P(43));
                        more.Click+=delegate{ShowAll(more);};
                        more.MouseUp+=delegate(object sender,MouseEventArgs e){if(e.Button==MouseButtons.Right)ShowAll(more);};
                    }
                } finally { ResumeLayout(false);rebuilding=false; }
            }
            foreach(var b in buttons)
            {
                Group g;
                if(b.Key==null){b.UpdateState(null,0,false,false,accent,scale);tips.SetToolTip(b,"Все приложения и закрепление");continue;}
                if(!groups.TryGetValue(b.Key,out g)){b.UpdateState(null,0,false,false,accent,scale);continue;}
                b.UpdateState(GetIcon(g.Path),g.Windows.Count,g.Windows.Any(w=>w.Handle==fg),IsPinned(g.Key),accent,scale);
                string title=g.Title+(g.Windows.Count>0?"\n"+String.Join("\n",g.Windows.Take(6).Select(w=>w.Title).ToArray()):" (закреплено)");
                if(tips.GetToolTip(b)!=title)tips.SetToolTip(b,title);
                b.AccessibleName=title;
            }
            // Icons are shared by buttons; prune only after the buttons were updated.
            foreach(var k in icons.Keys.Where(k=>!groups.Values.Any(g=>String.Equals(g.Path,k,StringComparison.OrdinalIgnoreCase))).ToArray())
            {icons[k].Dispose();icons.Remove(k);}
        }
        TaskButton AddButton(string key,int x,int width)
        {
            var b=new TaskButton{Key=key,Bounds=new Rectangle(x,0,Math.Max(1,width-1),Math.Max(1,ClientSize.Height)),BackColor=surface,TabStop=true};
            buttons.Add(b); Controls.Add(b); return b;
        }
        Image GetIcon(string path)
        {
            if(String.IsNullOrEmpty(path)||path.StartsWith(@"\\",StringComparison.Ordinal))return null;
            Image img;
            if(icons.TryGetValue(path,out img))return img;
            try { using(var icon=Icon.ExtractAssociatedIcon(path)){img=icon==null?SystemIcons.Application.ToBitmap():icon.ToBitmap();} }
            catch {img=SystemIcons.Application.ToBitmap();}
            icons[path]=img;return img;
        }
        void ClickGroup(string key,Control anchor)
        {
            ClosePreview();Group g;if(!groups.TryGetValue(key,out g))return;
            if(g.Windows.Count==0) Launch(g.Path);
            else if(g.Windows.Count==1) Activate(g.Windows[0],true);
            else ShowGroup(key,anchor);
        }
        static void Launch(string path)
        {
            try { if(ValidPin(path)&&File.Exists(path))Process.Start(new ProcessStartInfo(path){UseShellExecute=true}); }
            catch(Exception e){MessageBox.Show(e.Message,"Запуск приложения");}
        }
        ContextMenuStrip Menu()
        {
            ClosePreview();if(openMenu!=null)openMenu.Close();
            var m=new ContextMenuStrip{BackColor=Color.FromArgb(28,40,54),ForeColor=Color.White,Font=new Font("Segoe UI",10f),ShowImageMargin=false};
            openMenu=m;
            m.Closed+=delegate { if(openMenu==m)openMenu=null;var ownedFont=m.Font;m.Dispose();ownedFont.Dispose();layoutKey=null; };
            return m;
        }
        void ShowAll(Control anchor)
        {
            var m=Menu();
            foreach(var g in groups.Values.OrderBy(x=>x.Title,StringComparer.CurrentCultureIgnoreCase))
            {
                var item=new ToolStripMenuItem(g.Title+(g.Windows.Count>0?" ("+g.Windows.Count+")":""));
                FillGroup(item.DropDownItems,g);m.Items.Add(item);
            }
            if(m.Items.Count>0)m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Закрепить приложение…",null,delegate{ChoosePin();});
            m.Show(anchor,new Point(0,0),ToolStripDropDownDirection.AboveRight);
        }
        void ShowGroup(string key,Control anchor)
        {
            Group g;if(!groups.TryGetValue(key,out g))return;
            var m=Menu();FillGroup(m.Items,g);m.Show(anchor,new Point(0,0),ToolStripDropDownDirection.AboveRight);
        }
        void FillGroup(ToolStripItemCollection items,Group g)
        {
            foreach(var w in g.Windows)
            {
                var current=w;
                var entry=new ToolStripMenuItem(current.Title);
                entry.DropDownItems.Add("Переключиться",null,delegate{Activate(current,false);});
                entry.DropDownItems.Add("Свернуть",null,delegate{if(StillValid(current))ShowWindowAsync(current.Handle,6);});
                entry.DropDownItems.Add("Закрыть окно",null,delegate{if(StillValid(current))PostMessage(current.Handle,0x0010,IntPtr.Zero,IntPtr.Zero);});
                items.Add(entry);
            }
            string path=g.Path;
            if(ValidPin(path))
            {
                if(g.Windows.Count>0)items.Add(new ToolStripSeparator());
                items.Add("Запустить новое окно",null,delegate{Launch(path);});
                bool pinned=IsPinned(path);
                items.Add(pinned?"Открепить":"Закрепить",null,delegate{ChangePin(path,!pinned);});
            }
            if(items.Count==0)items.Add("Действия недоступны").Enabled=false;
        }
        static bool StillValid(WindowItem w)
        {uint p;return IsWindow(w.Handle)&&GetWindowThreadProcessId(w.Handle,out p)!=0&&p==w.Pid;}
        static void Activate(WindowItem w,bool toggle)
        {
            if(!StillValid(w))return;
            if(toggle&&GetForegroundWindow()==w.Handle&&!IsIconic(w.Handle)){ShowWindowAsync(w.Handle,6);return;}
            if(IsIconic(w.Handle))ShowWindowAsync(w.Handle,9);
            SetForegroundWindow(w.Handle);
        }
        static List<WindowItem> Scan()
        {
            var result=new List<WindowItem>();
            var paths=new Dictionary<uint,string>();
            EnumWindows(delegate(IntPtr h,IntPtr l){
                try {
                    if(!IsWindowVisible(h)||h==GetShellWindow())return true;
                    int ex=GetWindowLong(h,-20);
                    bool app=(ex&0x40000)!=0;
                    if(!app&&((ex&0x80)!=0||GetWindow(h,4)!=IntPtr.Zero))return true;
                    if((ex&0x08000000)!=0)return true;
                    int cloak; if(DwmGetWindowAttribute(h,14,out cloak,4)==0&&cloak!=0)return true;
                    var cls=new StringBuilder(128);GetClassName(h,cls,cls.Capacity);
                    if(new[]{"Shell_TrayWnd","Shell_SecondaryTrayWnd","Progman","WorkerW","Windows.UI.Core.CoreWindow"}.Contains(cls.ToString()))return true;
                    int len=GetWindowTextLength(h);if(len<=0)return true;
                    var title=new StringBuilder(Math.Min(len+1,1024));if(GetWindowText(h,title,title.Capacity)<=0)return true;
                    uint pid;GetWindowThreadProcessId(h,out pid);if(pid==0)return true;
                    string path;if(!paths.TryGetValue(pid,out path)){
                        path=null;IntPtr process=OpenProcess(0x1000,false,pid);
                        if(process!=IntPtr.Zero)try{var b=new StringBuilder(2048);int n=b.Capacity;if(QueryFullProcessImageName(process,0,b,ref n))path=b.ToString();}finally{CloseHandle(process);}
                        paths[pid]=path;
                    }
                    var screen=Screen.FromHandle(h);if(screen==null)return true;
                    result.Add(new WindowItem{Handle=h,Pid=pid,Title=title.ToString(),Device=screen.DeviceName,Path=path,Key=String.IsNullOrEmpty(path)?"pid:"+pid:path});
                } catch {}
                return true;
            },IntPtr.Zero);
            return result;
        }
        internal static string[] SelfTest()
        {
            var errors=new List<string>();
            if(ValidPin("relative.exe")||ValidPin(@"C:\test.txt")||ValidPin(@"C:relative.exe")||ValidPin(@"\\server\share\app.exe")||!ValidPin(@"C:\app.exe"))errors.Add("taskbar pin path validation");
            var keys=new[]{"app","APP","other"}.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if(keys.Length!=2)errors.Add("taskbar group identity");
            return errors.ToArray();
        }
        protected override void Dispose(bool disposing)
        {
            if(disposing){hoverTimer.Stop();hoverTimer.Dispose();ClosePreview();if(openMenu!=null)openMenu.Close();tips.Dispose();foreach(var img in icons.Values)img.Dispose();icons.Clear();}
            base.Dispose(disposing);
        }
        void ClosePreview(){var p=preview;preview=null;previewKey=null;if(p!=null){p.Close();p.Dispose();}}
        protected override void OnVisibleChanged(EventArgs e){base.OnVisibleChanged(e);if(!Visible)ClosePreview();}
        void HoverTick()
        {
            if(IsDisposed||!Visible||openMenu!=null){ClosePreview();hoverKey=null;return;}
            var now=DateTime.UtcNow;var cursor=Cursor.Position;
            var hit=buttons.FirstOrDefault(b=>b.Key!=null&&b.Visible&&b.RectangleToScreen(b.ClientRectangle).Contains(cursor));
            if(hit==null)
            {
                if(preview!=null&&preview.Bounds.Contains(cursor)){leaveSince=now;return;}
                if(preview!=null&&(now-leaveSince).TotalMilliseconds<350)return;
                ClosePreview();hoverKey=null;return;
            }
            leaveSince=now;
            if(!String.Equals(hoverKey,hit.Key,StringComparison.OrdinalIgnoreCase)){ClosePreview();hoverKey=hit.Key;hoverSince=now;return;}
            if(preview!=null|| (now-hoverSince).TotalMilliseconds<450)return;
            Group g;if(!groups.TryGetValue(hit.Key,out g)||g.Windows.Count==0)return;
            var entries=g.Windows.Where(StillValid).Take(4).ToArray();if(entries.Length==0)return;
            try{
                var items=entries.Select(w=>new TaskbarPreview.Entry{Handle=w.Handle,Title=w.Title,Activate=delegate{ClosePreview();Activate(w,false);}}).ToArray();
                var screen=Screen.FromControl(hit);var anchor=hit.RectangleToScreen(hit.ClientRectangle);
                preview=new TaskbarPreview(items,screen.WorkingArea,anchor,scale);previewKey=hit.Key;preview.Show();
                tips.Hide(hit);
            }catch{ClosePreview();}
        }
        sealed class TaskButton:Button
        {
            public string Key;
            Image icon; int count; bool active,pinned;Color accent;float dpi=1;
            public TaskButton(){SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);FlatStyle=FlatStyle.Flat;FlatAppearance.BorderSize=0;}
            public void UpdateState(Image image,int n,bool a,bool p,Color color,float s)
            {if(icon==image&&count==n&&active==a&&pinned==p&&accent==color&&dpi==s)return;icon=image;count=n;active=a;pinned=p;accent=color;dpi=s;Invalidate();}
            protected override void OnPaint(PaintEventArgs e)
            {
                var g=e.Graphics;g.Clear(BackColor);if(Width<4||Height<4)return;
                g.SmoothingMode=SmoothingMode.AntiAlias;
                bool hot=ClientRectangle.Contains(PointToClient(Cursor.Position));
                if(active||hot||Focused)using(var b=new SolidBrush(Color.FromArgb(42,59,76)))g.FillRectangle(b,2,2,Width-4,Height-4);
                int size=Math.Max(1,Math.Min((int)(24*dpi),Math.Min(Width-6,Height-8)));
                var rect=new Rectangle((Width-size)/2,(Height-size)/2,size,size);
                if(icon!=null)g.DrawImage(icon,rect);
                else TextRenderer.DrawText(g,Key==null?"•••":"▣",Font,rect,Color.White,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPadding);
                if(count>0||pinned)using(var b=new SolidBrush(active?accent:Color.FromArgb(120,140,159)))g.FillRectangle(b,Width/3,Height-4,Math.Max(1,Width/3),2);
                if(count>1)TextRenderer.DrawText(g,count.ToString(),Font,new Rectangle(Width-18,1,18,17),Color.White,TextFormatFlags.Right|TextFormatFlags.NoPadding);
            }
            protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);Invalidate();}
            protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);Invalidate();}
        }
        delegate bool EnumProc(IntPtr h,IntPtr l);
        [DllImport("user32.dll")]static extern bool EnumWindows(EnumProc fn,IntPtr l);
        [DllImport("user32.dll")]static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")]static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")]static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")]static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")]static extern IntPtr GetWindow(IntPtr h,uint c);
        [DllImport("user32.dll")]static extern int GetWindowLong(IntPtr h,int i);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int GetClassName(IntPtr h,StringBuilder b,int n);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int GetWindowText(IntPtr h,StringBuilder b,int n);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll")]static extern uint GetWindowThreadProcessId(IntPtr h,out uint p);
        [DllImport("user32.dll")]static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")]static extern bool ShowWindowAsync(IntPtr h,int c);
        [DllImport("user32.dll")]static extern bool PostMessage(IntPtr h,uint m,IntPtr w,IntPtr l);
        [DllImport("dwmapi.dll")]static extern int DwmGetWindowAttribute(IntPtr h,int a,out int v,int n);
        [DllImport("kernel32.dll")]static extern IntPtr OpenProcess(uint a,bool i,uint p);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]static extern bool QueryFullProcessImageName(IntPtr h,uint f,StringBuilder b,ref int n);
        [DllImport("kernel32.dll")]static extern bool CloseHandle(IntPtr h);
    }
}
