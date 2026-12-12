using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DesktopScenes
{
    // Live DWM thumbnails. No PrintWindow, screenshots, polling or foreground capture.
    internal sealed class TaskbarPreview:Form
    {
        internal sealed class Entry {public IntPtr Handle;public string Title;public Action Activate;}
        readonly Entry[] entries;
        readonly List<IntPtr> thumbnails=new List<IntPtr>();
        readonly List<Rectangle> cards=new List<Rectangle>(), imageAreas=new List<Rectangle>();
        readonly List<bool> ready=new List<bool>();
        readonly Font titleFont;
        public TaskbarPreview(Entry[] items,Rectangle work,Rectangle anchor,float scale)
        {
            if(items==null||items.Length==0)throw new ArgumentException("items");
            entries=items;
            FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;TopMost=true;StartPosition=FormStartPosition.Manual;
            BackColor=Color.FromArgb(20,29,39);ForeColor=Color.White;DoubleBuffered=true;AutoScaleMode=AutoScaleMode.None;
            titleFont=new Font("Segoe UI",10f);
            int pad=Math.Max(4,(int)(8*scale)),titleH=Math.Max(20,(int)(26*scale));
            int width=Math.Min(work.Width-2*pad,items.Length*Math.Max(130,(int)(210*scale))+pad*(items.Length+1));
            int height=Math.Min(work.Height/2,Math.Max(105,(int)(150*scale))+titleH+2*pad);
            if(width<=pad*(items.Length+1)+items.Length*32||height<=titleH+2*pad+20)throw new ArgumentException("work area");
            int x=Math.Max(work.Left,Math.Min(work.Right-width,anchor.Left+anchor.Width/2-width/2));
            int y=Math.Max(work.Top,Math.Min(work.Bottom-height,anchor.Top-height-pad));
            Bounds=new Rectangle(x,y,width,height);
            int cardWidth=(width-pad*(items.Length+1))/items.Length;
            for(int i=0;i<items.Length;i++){
                var card=new Rectangle(pad+i*(cardWidth+pad),pad,cardWidth,height-2*pad);
                cards.Add(card);imageAreas.Add(new Rectangle(card.X+2,card.Y+titleH,card.Width-4,card.Height-titleH-2));ready.Add(false);
            }
            Cursor=Cursors.Hand;AccessibleName="Предпросмотр открытых окон";
        }
        protected override bool ShowWithoutActivation{get{return true;}}
        protected override CreateParams CreateParams{get{var p=base.CreateParams;p.ExStyle|=0x08000000|0x80;return p;}}
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            for(int i=0;i<entries.Length;i++){
                IntPtr thumb=IntPtr.Zero;
                try {
                    if(DwmRegisterThumbnail(Handle,entries[i].Handle,out thumb)!=0||thumb==IntPtr.Zero)continue;
                    thumbnails.Add(thumb);
                    NativeSize size;var dest=imageAreas[i];
                    if(DwmQueryThumbnailSourceSize(thumb,out size)==0&&size.cx>0&&size.cy>0){
                        double fit=Math.Min((double)dest.Width/size.cx,(double)dest.Height/size.cy);
                        int w=Math.Max(1,(int)(size.cx*fit)),h=Math.Max(1,(int)(size.cy*fit));
                        dest=new Rectangle(dest.X+(dest.Width-w)/2,dest.Y+(dest.Height-h)/2,w,h);
                    }
                    var prop=new Properties{flags=1|4|8|16,dest=NativeRect.From(dest),opacity=255,visible=true,clientOnly=false};
                    ready[i]=DwmUpdateThumbnailProperties(thumb,ref prop)==0;
                }catch{}
            }
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            for(int i=0;i<cards.Count;i++)
            {
                var card=cards[i];using(var brush=new SolidBrush(Color.FromArgb(29,42,55)))e.Graphics.FillRectangle(brush,card);
                TextRenderer.DrawText(e.Graphics,entries[i].Title,titleFont,new Rectangle(card.X+6,card.Y+2,card.Width-12,imageAreas[i].Top-card.Y-4),ForeColor,TextFormatFlags.EndEllipsis|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPadding);
                if(!ready[i])TextRenderer.DrawText(e.Graphics,"Нет предпросмотра",titleFont,imageAreas[i],Color.LightGray,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis);
            }
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);if(e.Button!=MouseButtons.Left)return;
            for(int i=0;i<cards.Count;i++)if(cards[i].Contains(e.Location)){var action=entries[i].Activate;if(action!=null)action();return;}
        }
        void ReleaseThumbnails(){foreach(var t in thumbnails)try{DwmUnregisterThumbnail(t);}catch{}thumbnails.Clear();}
        protected override void OnHandleDestroyed(EventArgs e){ReleaseThumbnails();base.OnHandleDestroyed(e);}
        protected override void Dispose(bool disposing){if(disposing){ReleaseThumbnails();titleFont.Dispose();}base.Dispose(disposing);}
        [StructLayout(LayoutKind.Sequential)]struct NativeRect{public int left,top,right,bottom;public static NativeRect From(Rectangle r){return new NativeRect{left=r.Left,top=r.Top,right=r.Right,bottom=r.Bottom};}}
        [StructLayout(LayoutKind.Sequential)]struct NativeSize{public int cx,cy;}
        [StructLayout(LayoutKind.Sequential)]struct Properties{public uint flags;public NativeRect dest,src;public byte opacity;[MarshalAs(UnmanagedType.Bool)]public bool visible;[MarshalAs(UnmanagedType.Bool)]public bool clientOnly;}
        [DllImport("dwmapi.dll")]static extern int DwmRegisterThumbnail(IntPtr dest,IntPtr source,out IntPtr thumbnail);
        [DllImport("dwmapi.dll")]static extern int DwmUnregisterThumbnail(IntPtr thumbnail);
        [DllImport("dwmapi.dll")]static extern int DwmQueryThumbnailSourceSize(IntPtr thumbnail,out NativeSize size);
        [DllImport("dwmapi.dll")]static extern int DwmUpdateThumbnailProperties(IntPtr thumbnail,ref Properties properties);
    }
}
