using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;

namespace DesktopScenes
{
    // Documented Shell appbar registration. No process injection, Explorer patching,
    // or global SPI_SETWORKAREA (which is not safe for multiple displays).
    internal sealed class TaskbarWorkArea
    {
        const uint New=0, Remove=1, Query=2, Set=3, Bottom=3;
        readonly uint callback=RegisterWindowMessage("DesktopScenes.AppBarPosition.v1");
        readonly uint explorerRestart=RegisterWindowMessage("TaskbarCreated");
        IntPtr registered;
        Rectangle monitor, reservation;
        int height;
        bool dirty=true, adjusting;
        DateTime retry=DateTime.MinValue;

        public bool IsPositionChange(int message,IntPtr wparam)
        {return callback!=0&&message==(int)callback&&wparam.ToInt64()==1;}
        public void InvalidatePosition(){if(!adjusting)dirty=true;}
        public bool IsExplorerRestart(int msg){return explorerRestart!=0&&msg==(int)explorerRestart;}
        public void ForgetRegistration(){registered=IntPtr.Zero;reservation=Rectangle.Empty;monitor=Rectangle.Empty;height=0;dirty=true;retry=DateTime.MinValue;}
        static Rectangle Proposed(Rectangle screen,int height)
        {return new Rectangle(screen.Left,screen.Bottom-Math.Min(screen.Height,Math.Max(1,height)),screen.Width,Math.Min(screen.Height,Math.Max(1,height)));}
        public bool TryReserve(IntPtr hwnd,Rectangle screen,int pixels,out Rectangle result)
        {
            result=Rectangle.Empty;
            if(hwnd==IntPtr.Zero||callback==0||screen.Width<=0||screen.Height<=pixels*2)return false;
            if(registered!=IntPtr.Zero&&registered!=hwnd)Release();
            if(DateTime.UtcNow<retry)return false;
            try
            {
                adjusting=true;
                if(registered==IntPtr.Zero)
                {
                    var registration=Data(hwnd);
                    if(SHAppBarMessage(New,ref registration)==UIntPtr.Zero){retry=DateTime.UtcNow.AddSeconds(5);return false;}
                    registered=hwnd;dirty=true;
                }
                if(dirty||monitor!=screen||height!=pixels)
                {
                    var proposal=Data(hwnd);proposal.edge=Bottom;proposal.rect=NativeRect.From(Proposed(screen,pixels));
                    if(SHAppBarMessage(Query,ref proposal)==UIntPtr.Zero){Release();retry=DateTime.UtcNow.AddSeconds(5);return false;}
                    proposal.rect.top=proposal.rect.bottom-pixels;
                    Rectangle queried=proposal.rect.ToRectangle();
                    if(queried.Width<=0||queried.Height!=pixels||!screen.Contains(queried)){Release();retry=DateTime.UtcNow.AddSeconds(5);return false;}
                    if(queried!=reservation||monitor!=screen||height!=pixels)
                    {
                        if(SHAppBarMessage(Set,ref proposal)==UIntPtr.Zero){Release();retry=DateTime.UtcNow.AddSeconds(5);return false;}
                        reservation=proposal.rect.ToRectangle();
                    }
                    monitor=screen;height=pixels;dirty=false;
                }
                if(reservation.Width<=0||reservation.Height!=pixels||!screen.Contains(reservation)){Release();return false;}
                result=reservation;return true;
            }
            catch{Release();retry=DateTime.UtcNow.AddSeconds(5);return false;}
            finally{adjusting=false;}
        }
        public void Release()
        {
            if(registered!=IntPtr.Zero)
            {
                var h=registered;registered=IntPtr.Zero;
                try{var d=Data(h);SHAppBarMessage(Remove,ref d);}catch{}
            }
            reservation=Rectangle.Empty;monitor=Rectangle.Empty;height=0;dirty=true;retry=DateTime.MinValue;
        }
        AppBarData Data(IntPtr h)
        {return new AppBarData{size=(uint)Marshal.SizeOf(typeof(AppBarData)),window=h,callback=callback};}
        internal static string[] SelfTest()
        {
            var errors=new List<string>();
            if(Proposed(new Rectangle(0,0,2560,1080),78)!=new Rectangle(0,1002,2560,78))errors.Add("appbar primary geometry");
            if(Proposed(new Rectangle(-1920,-200,1920,1080),90)!=new Rectangle(-1920,790,1920,90))errors.Add("appbar negative monitor geometry");
            if(Proposed(new Rectangle(0,0,100,20),90)!=new Rectangle(0,0,100,20))errors.Add("appbar bounded geometry");
            return errors.ToArray();
        }
        [StructLayout(LayoutKind.Sequential)]struct NativeRect
        {
            public int left,top,right,bottom;
            public static NativeRect From(Rectangle r){return new NativeRect{left=r.Left,top=r.Top,right=r.Right,bottom=r.Bottom};}
            public Rectangle ToRectangle(){return Rectangle.FromLTRB(left,top,right,bottom);}
        }
        [StructLayout(LayoutKind.Sequential)]struct AppBarData
        {public uint size;public IntPtr window;public uint callback,edge;public NativeRect rect;public IntPtr param;}
        [DllImport("shell32.dll")]static extern UIntPtr SHAppBarMessage(uint message,ref AppBarData data);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern uint RegisterWindowMessage(string name);
    }
}
