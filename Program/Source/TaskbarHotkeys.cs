using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DesktopScenes
{
    // Explicit, non-system hotkeys. Never hooks or suppresses the Windows key.
    // Ctrl+Alt+Shift+F11 belongs exclusively to the independent watchdog.
    internal sealed class TaskbarHotkeys:NativeWindow,IDisposable
    {
        const uint Modifiers=0x4007;
        const int WmHotkey=0x0312;
        static readonly string[] Commands={"start","search","files","quick"};
        static readonly uint[] Keys={0x76,0x77,0x78,0x79};
        const int BaseId=0x5340;
        readonly List<int> registered=new List<int>();
        readonly Action<string> invoke,log;
        bool disposed;
        public TaskbarHotkeys(Action<string> invoke,Action<string> log)
        {
            this.invoke=invoke;this.log=log;
            try {
                CreateHandle(new CreateParams{Caption="DesktopScenes.Hotkeys",Parent=new IntPtr(-3)});
                for(int i=0;i<Keys.Length;i++){
                    int id=BaseId+i;
                    if(RegisterHotKey(Handle,id,Modifiers,Keys[i]))registered.Add(id);
                    else if(log!=null)log("Hotkey Ctrl+Alt+Shift+F"+(7+i)+" unavailable; Windows error "+Marshal.GetLastWin32Error());
                }
            }catch{Dispose();throw;}
        }
        protected override void WndProc(ref Message m)
        {
            if(m.Msg==WmHotkey&&!disposed&&registered.Contains(m.WParam.ToInt32()))
            {
                int i=m.WParam.ToInt32()-BaseId;
                try{if(i>=0&&i<Commands.Length&&invoke!=null)invoke(Commands[i]);}
                catch(Exception ex){if(log!=null)log("Taskbar hotkey: "+ex.Message);}
                return;
            }
            base.WndProc(ref m);
        }
        public void Dispose()
        {
            if(disposed)return;disposed=true;
            foreach(int id in registered)try{UnregisterHotKey(Handle,id);}catch{}
            registered.Clear();if(Handle!=IntPtr.Zero)DestroyHandle();
        }
        // Only called after an explicit click. Never runs as a global hook or
        // background event. If modifiers are physically held, do not synthesize.
        internal static bool OpenWindowsNotifications()
        {
            foreach(int key in new[]{0x10,0x11,0x12,0x5B,0x5C})if((GetAsyncKeyState(key)&0x8000)!=0)return false;
            try{
                keybd_event(0x5B,0,0,UIntPtr.Zero);
                keybd_event(0x4E,0,0,UIntPtr.Zero);
                keybd_event(0x4E,0,2,UIntPtr.Zero);
                return true; // Input sent, not proof the OS flyout appeared.
            }catch{return false;}
            finally{keybd_event(0x5B,0,2,UIntPtr.Zero);}
        }
        internal static string[] SelfTest()
        {
            var errors=new List<string>();
            if(Keys.Length!=Commands.Length||Keys.Distinct().Count()!=Keys.Length||Commands.Distinct().Count()!=Commands.Length||Keys.Contains(0x7Au))errors.Add("taskbar hotkey uniqueness and emergency separation");
            if(Modifiers!=0x4007||Keys[0]!=0x76||Keys[Keys.Length-1]!=0x79)errors.Add("taskbar hotkey mapping");
            return errors.ToArray();
        }
        [DllImport("user32.dll",SetLastError=true)]static extern bool RegisterHotKey(IntPtr hwnd,int id,uint modifiers,uint key);
        [DllImport("user32.dll",SetLastError=true)]static extern bool UnregisterHotKey(IntPtr hwnd,int id);
        [DllImport("user32.dll")]static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")]static extern void keybd_event(byte key,byte scan,uint flags,UIntPtr extra);
    }
}
