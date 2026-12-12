// Session-only taskbar replacement. The separate guard, not the UI host, is
// responsible for hiding/restoring validated Explorer taskbar windows. It stops
// on host exit, lost heartbeat, explicit stop, or Ctrl+Alt+Shift+F11.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DesktopScenes {
 internal sealed class TaskbarGuard : IDisposable {
  const string PrimaryClass="Shell_TrayWnd", SecondaryClass="Shell_SecondaryTrayWnd";
  const int Hidden=0, ShowNoActivate=4, PollMs=100, HeartbeatMs=6000, VerifyMs=2500, RestoreMs=1500;
  const int EmergencyId=0x5D31;
  const int LedgerHeader=32, LedgerRecord=24, LedgerCapacity=128, LedgerBytes=LedgerHeader+LedgerRecord*LedgerCapacity;
  const uint WmHotkey=0x0312, PmRemove=1, EmergencyModifiers=0x4007, VkF11=0x7A;
  [StructLayout(LayoutKind.Sequential)] struct Message {public IntPtr hwnd;public uint message;public UIntPtr wParam;public IntPtr lParam;public uint time;public int x,y;public uint reserved;}
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent,IntPtr after,string cls,string title);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd,StringBuilder name,int size);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
  [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool IsWindowVisible(IntPtr hwnd);
  [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool IsWindow(IntPtr hwnd);
  [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access,[MarshalAs(UnmanagedType.Bool)] bool inherit,uint pid);
  [DllImport("kernel32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool CloseHandle(IntPtr handle);
  [DllImport("kernel32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool ProcessIdToSessionId(uint pid,out uint session);
  [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool QueryFullProcessImageName(IntPtr process,uint flags,StringBuilder name,ref int length);
  [DllImport("kernel32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool GetProcessTimes(IntPtr process,out long creation,out long exit,out long kernel,out long user);
  [DllImport("kernel32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool GetExitCodeProcess(IntPtr process,out uint code);
  [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool ShowWindowAsync(IntPtr hwnd,int command);
  [DllImport("user32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool RegisterHotKey(IntPtr hwnd,int id,uint modifiers,uint vk);
  [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool UnregisterHotKey(IntPtr hwnd,int id);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool PeekMessage(out Message msg,IntPtr hwnd,uint min,uint max,uint remove);
  sealed class Tray {
   public IntPtr Window; public int Pid; public long Started; public string Class;
  }
  static bool Same(Tray a,Tray b) {return a!=null&&b!=null&&a.Window==b.Window&&a.Pid==b.Pid&&a.Started==b.Started&&String.Equals(a.Class,b.Class,StringComparison.Ordinal);}
  static bool TrayClass(string name){return name==PrimaryClass||name==SecondaryClass;}
  static bool ValidNonce(string nonce){Guid id;return nonce!=null&&nonce.Length==32&&Guid.TryParseExact(nonce,"N",out id);}
  static string Name(string nonce,string suffix){return "Local\\DesktopScenes.TaskbarGuard."+nonce+"."+suffix;}
  static bool SamePath(string a,string b){try{return String.Equals(Path.GetFullPath(a),Path.GetFullPath(b),StringComparison.OrdinalIgnoreCase);}catch{return false;}}
  static bool TimedOut(long elapsed,long last,int limit){return elapsed-last>=limit;}
  static Tray Identify(IntPtr hwnd,int session){
   if(hwnd==IntPtr.Zero)return null;
   try{
    StringBuilder cls=new StringBuilder(128);if(GetClassName(hwnd,cls,cls.Capacity)==0||!TrayClass(cls.ToString()))return null;
    uint id;if(GetWindowThreadProcessId(hwnd,out id)==0||id==0||id>Int32.MaxValue)return null;
    uint actualSession;if(!ProcessIdToSessionId(id,out actualSession)||actualSession!=(uint)session)return null;
    // Limited query access works across 32/64-bit processes without enumerating
    // Explorer's loaded modules every 100 ms.
    IntPtr process=OpenProcess(0x1000,false,id);if(process==IntPtr.Zero)return null;
    try{
     string explorer=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe");
     var image=new StringBuilder(1024);int len=image.Capacity;long started,exit,kernel,user;uint code;
     if(!QueryFullProcessImageName(process,0,image,ref len)||!SamePath(image.ToString(),explorer)||!GetProcessTimes(process,out started,out exit,out kernel,out user)||started<=0||!GetExitCodeProcess(process,out code)||code!=259)return null;
     // Confirm the window has not changed owners while querying the process.
     uint again;if(GetWindowThreadProcessId(hwnd,out again)==0||again!=id)return null;
     var check=new StringBuilder(128);if(GetClassName(hwnd,check,check.Capacity)==0||check.ToString()!=cls.ToString())return null;
     return new Tray{Window=hwnd,Pid=(int)id,Started=started,Class=cls.ToString()};
    }finally{CloseHandle(process);}
   }catch{return null;}
  }
  static bool Scan(int session,out List<Tray> trays){
   trays=new List<Tray>();bool primary=false;
   try{
    foreach(string cls in new[]{PrimaryClass,SecondaryClass}){
     IntPtr prev=IntPtr.Zero;
     for(int i=0;i<64;i++){
      IntPtr hwnd=FindWindowEx(IntPtr.Zero,prev,cls,null);if(hwnd==IntPtr.Zero)break;
      if(hwnd==prev||i==63)return false;prev=hwnd;
      Tray t=Identify(hwnd,session);if(t==null||t.Class!=cls)return false;
      trays.Add(t);if(cls==PrimaryClass)primary=true;
     }
    }
    return primary;
   }catch{return false;}
  }
  // Observe actual HWND visibility, not merely the ABM_GETSTATE auto-hide flag.
  internal static bool TryGet(out bool fullyHidden){
   fullyHidden=false;
   try{using(Process self=Process.GetCurrentProcess()){
    List<Tray> trays;if(!Scan(self.SessionId,out trays))return false;
    foreach(Tray t in trays)if(IsWindowVisible(t.Window))return true;
    fullyHidden=true;return true;
   }}catch{return false;}
  }
  readonly object gate=new object();
  Process child; EventWaitHandle stop,pulse,ready; MemoryMappedFile ledgerFile; MemoryMappedViewAccessor ledger; bool stopping,disposed;
  void ReleaseHandles(){
   if(child!=null){child.Dispose();child=null;}
   if(stop!=null){stop.Dispose();stop=null;}
   if(pulse!=null){pulse.Dispose();pulse=null;}
   if(ready!=null){ready.Dispose();ready=null;}
   if(ledger!=null){ledger.Dispose();ledger=null;}
   if(ledgerFile!=null){ledgerFile.Dispose();ledgerFile=null;}
   stopping=false;
  }
  // The host can restore only the precise identities entered by the child
  // before hide (not every taskbar). Read the shared ledger only after exit.
  static bool LedgerAppend(MemoryMappedViewAccessor view,Tray tray){
   int n=view.ReadInt32(12);if(n<0||n>=LedgerCapacity)return false;
   long pos=LedgerHeader+LedgerRecord*n;
   view.Write(pos,tray.Window.ToInt64());view.Write(pos+8,tray.Pid);view.Write(pos+12,tray.Class==PrimaryClass?1:2);view.Write(pos+16,tray.Started);
   // Commit count last; the child always commits before posting SW_HIDE.
   Thread.MemoryBarrier();view.Write(12,n+1);view.Flush();return true;
  }
  static Dictionary<IntPtr,Tray> LedgerRead(MemoryMappedViewAccessor view){
   var result=new Dictionary<IntPtr,Tray>();int n=view.ReadInt32(12);if(n<0||n>LedgerCapacity)return result;
   for(int i=0;i<n;i++){
    long pos=LedgerHeader+LedgerRecord*i,raw=view.ReadInt64(pos);int pid=view.ReadInt32(pos+8),cls=view.ReadInt32(pos+12);long at=view.ReadInt64(pos+16);
    if(raw==0||pid<=0||at<=0||(cls!=1&&cls!=2))continue;IntPtr hwnd=new IntPtr(raw);
    result[hwnd]=new Tray{Window=hwnd,Pid=pid,Started=at,Class=cls==1?PrimaryClass:SecondaryClass};
   }
   return result;
  }
  void RecoverAbandonedGuard(){
   if(ledger==null||ledger.ReadInt32(8)==1)return;
   try{using(Process self=Process.GetCurrentProcess())RestoreOwned(LedgerRead(ledger),self.SessionId);}catch{}
   // 1 = originally disabled, 2 = originally enabled, 0 = untouched.
   // Only undo the guard's true state if currently observed and original false.
   try{bool state;if(ledger.ReadInt32(4)==1&&TaskbarAutoHide.TryGet(out state)&&state){string error;var recovery=new TaskbarAutoHide();recovery.SetForSession(false,out error);}}catch{}
   Host.Log("Taskbar guard exited without completing restoration; host attempted recorded-state recovery.");
  }
  void Reap(){if(child!=null){bool exited;try{exited=child.HasExited;}catch{return;}if(exited){try{if(child.ExitCode!=0)Host.Log("Taskbar guard exited: "+child.ExitCode);RecoverAbandonedGuard();}catch{}ReleaseHandles();}}}
  internal bool Requested{get{lock(gate){Reap();return child!=null&&!stopping;}}}
  internal bool Running{get{lock(gate){Reap();return child!=null;}}}
  internal bool Ready{get{lock(gate){Reap();return child!=null&&!stopping&&ready!=null&&ready.WaitOne(0);}}}
  internal bool SetForSession(bool desired,out string error){
   error=null;lock(gate){
    if(disposed){error="Защитный процесс уже завершён.";return false;}
    Reap();if(!desired)return RestoreSession();
    if(child!=null){if(!stopping)return true;error="Windows ещё восстанавливает панель. Повторите через секунду.";return false;}
    try{
     string nonce=Guid.NewGuid().ToString("N");bool a,b,c;
     stop=new EventWaitHandle(false,EventResetMode.ManualReset,Name(nonce,"Stop"),out a);
     pulse=new EventWaitHandle(false,EventResetMode.AutoReset,Name(nonce,"Pulse"),out b);
     ready=new EventWaitHandle(false,EventResetMode.ManualReset,Name(nonce,"Ready"),out c);
     if(!a||!b||!c)throw new IOException("Guard event collision");
     ledgerFile=MemoryMappedFile.CreateNew(Name(nonce,"Ledger"),LedgerBytes);
     ledger=ledgerFile.CreateViewAccessor();
     using(Process self=Process.GetCurrentProcess()){
      string args="--taskbar-guard "+self.Id.ToString(CultureInfo.InvariantCulture)+" "+self.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)+" "+nonce;
      child=Process.Start(new ProcessStartInfo(self.MainModule.FileName,args){UseShellExecute=false,CreateNoWindow=true});
     }
     if(child==null)throw new InvalidOperationException("Не удалось запустить защитный процесс.");
     pulse.Set();return true;
    }catch(Exception ex){if(stop!=null)try{stop.Set();}catch{}ReleaseHandles();error="Не удалось запустить защиту панели: "+ex.Message;return false;}
   }
  }
  internal void Pulse(){lock(gate){Reap();if(child!=null&&!stopping&&pulse!=null)try{pulse.Set();}catch{}}}
  internal bool RestoreSession(){lock(gate){Reap();if(child==null)return true;try{stop.Set();stopping=true;return true;}catch{return false;}}}
  public void Dispose(){
   lock(gate){
    if(disposed)return;disposed=true;RestoreSession();
    // Never force-kill the child: it may still be restoring Explorer.
    if(child!=null)try{child.WaitForExit(2000);}catch{}
    Reap();ReleaseHandles();
   }
  }
  static bool Emergency(){Message m;while(PeekMessage(out m,IntPtr.Zero,WmHotkey,WmHotkey,PmRemove)){if(m.wParam.ToUInt64()==(ulong)EmergencyId)return true;}return false;}
  static bool ParentValid(Process parent,Process self,long started){
   try{return parent.Id!=self.Id&&!parent.HasExited&&parent.SessionId==self.SessionId&&parent.StartTime.ToUniversalTime().Ticks==started&&SamePath(parent.MainModule.FileName,self.MainModule.FileName)&&parent.Handle!=IntPtr.Zero;}catch{return false;}
  }
  static bool RestoreOwned(Dictionary<IntPtr,Tray> owned,int session){
   // Revalidate identity before every action: HWNDs and PIDs may be reused.
   // A previous asynchronous SW_HIDE may not have been delivered yet, so show
   // each recorded window even if it is currently visible. Queue order wins.
   foreach(Tray t in owned.Values)if(Same(t,Identify(t.Window,session)))try{ShowWindowAsync(t.Window,ShowNoActivate);}catch{}
   Stopwatch watch=Stopwatch.StartNew();while(watch.ElapsedMilliseconds<RestoreMs){
    bool pending=false;foreach(Tray t in owned.Values)if(Same(t,Identify(t.Window,session))&&!IsWindowVisible(t.Window)){pending=true;try{ShowWindowAsync(t.Window,ShowNoActivate);}catch{}}
    if(!pending)break;Thread.Sleep(PollMs);
   }
   foreach(Tray t in owned.Values){Tray current=Identify(t.Window,session);if((Same(t,current)||current==null&&IsWindow(t.Window))&&!IsWindowVisible(t.Window))return false;}
   return true;
  }
  // Child entry point, dispatched before the normal application mutex. No shell
  // changes occur without all private parent events, validation and emergency key.
  internal static int RunChild(string[] args){
   int pid;long started;
   if(args==null||args.Length!=4||args[0]!="--taskbar-guard"||!Int32.TryParse(args[1],NumberStyles.None,CultureInfo.InvariantCulture,out pid)||pid<=0||!Int64.TryParse(args[2],NumberStyles.None,CultureInfo.InvariantCulture,out started)||started<=0||!ValidNonce(args[3]))return 2;
   string nonce=args[3];
   try{using(Process parent=Process.GetProcessById(pid))using(Process self=Process.GetCurrentProcess())
    using(EventWaitHandle stop=EventWaitHandle.OpenExisting(Name(nonce,"Stop")))
    using(EventWaitHandle pulse=EventWaitHandle.OpenExisting(Name(nonce,"Pulse")))
    using(EventWaitHandle ready=EventWaitHandle.OpenExisting(Name(nonce,"Ready")))
    using(MemoryMappedFile map=MemoryMappedFile.OpenExisting(Name(nonce,"Ledger")))
    using(MemoryMappedViewAccessor view=map.CreateViewAccessor())
    using(Mutex mutex=new Mutex(false,"Local\\DesktopScenes.TaskbarGuard.Owner")){
     if(!ParentValid(parent,self,started)||stop.WaitOne(0))return 2;
     bool locked=false;
     try{
      try{locked=mutex.WaitOne(1500);}catch(AbandonedMutexException){locked=true;}
      if(!locked||parent.HasExited||stop.WaitOne(0)||!pulse.WaitOne(1000))return 2;
      // A thread-level hotkey is mandatory. Fail open if occupied or unavailable.
      if(!RegisterHotKey(IntPtr.Zero,EmergencyId,EmergencyModifiers,VkF11)){Host.Log("Taskbar guard: emergency hotkey unavailable (Ctrl+Alt+Shift+F11)");return 2;}
      var owned=new Dictionary<IntPtr,Tray>(); var preference=new TaskbarAutoHide();
      try{
       int session=self.SessionId;List<Tray> initial;
       if(!Scan(session,out initial)||stop.WaitOne(0)||parent.HasExited)return 2;
       // Release reserved taskbar work area, tracking prior preference. Actual
       // visibility suppression is separate from auto-hide; restore both on exit.
       bool original;if(!TaskbarAutoHide.TryGet(out original)||parent.HasExited||stop.WaitOne(0))return 2;
       view.Write(4,original?2:1);view.Flush();
       if(parent.HasExited||stop.WaitOne(0))return 2;
       string error;if(!preference.SetForSession(true,out error)){Host.Log("Taskbar guard: "+error);return 2;}
       Stopwatch clock=Stopwatch.StartNew();long lastPulse=0,badSince=-1;bool signalled=false;
       while(!parent.HasExited&&!stop.WaitOne(0)){
        long now=clock.ElapsedMilliseconds;if(pulse.WaitOne(0))lastPulse=now;
        if(Emergency()){Host.Log("Taskbar guard: restored by Ctrl+Alt+Shift+F11");break;}
        if(TimedOut(now,lastPulse,HeartbeatMs)){Host.Log("Taskbar guard: heartbeat lost; restoring Explorer");break;}
        List<Tray> trays;bool found=Scan(session,out trays),allHidden=found;
        if(found){
         foreach(Tray tray in trays){
          if(!IsWindowVisible(tray.Window))continue;allHidden=false;
          if(!Same(tray,Identify(tray.Window,session)))continue;
          // Record before asynchronous hide. Only windows visible to this guard
          // can be restored by it, including recreated Explorer tray HWNDs.
          Tray previous;if(!owned.TryGetValue(tray.Window,out previous)||!Same(previous,tray)){
           if(!LedgerAppend(view,tray)){Host.Log("Taskbar guard: ownership ledger full; restoring Explorer");return 3;}
           owned[tray.Window]=tray;
          }
          if(parent.HasExited||stop.WaitOne(0))break;
          ShowWindowAsync(tray.Window,Hidden);
         }
         // Forget dead/reused handles without asking Explorer to show them.
         foreach(IntPtr hwnd in new List<IntPtr>(owned.Keys)){Tray current=Identify(hwnd,session);if(!IsWindow(hwnd)||(current!=null&&!Same(owned[hwnd],current)))owned.Remove(hwnd);}
        }
        if(allHidden){badSince=-1;if(!signalled){ready.Set();signalled=true;}}
        else{if(badSince<0)badSince=now;if(TimedOut(now,badSince,VerifyMs)){Host.Log("Taskbar guard: unable to verify hiding; restoring Explorer");return 3;}}
        if(stop.WaitOne(PollMs))break;
       }
       return 0;
      }finally{
       // Keep both restoration paths even if the other fails.
       bool visibleRestored=false,preferenceRestored=false;
       try{visibleRestored=RestoreOwned(owned,self.SessionId);}catch{}
       try{preferenceRestored=preference.RestoreSession();}catch{}
       try{preference.Dispose();}catch{}
       if(visibleRestored&&preferenceRestored)try{view.Write(8,1);view.Flush();}catch{}
       UnregisterHotKey(IntPtr.Zero,EmergencyId);
      }
     }finally{if(locked)mutex.ReleaseMutex();}
   }}catch(Exception ex){Host.Log("Taskbar guard failure: "+ex.Message);return 2;}
  }
  internal static string[] SelfTest(){
   var errors=new List<string>();var a=new Tray{Window=new IntPtr(10),Pid=7,Started=4,Class=PrimaryClass};
   if(!Same(a,new Tray{Window=new IntPtr(10),Pid=7,Started=4,Class=PrimaryClass})||Same(a,new Tray{Window=new IntPtr(10),Pid=7,Started=5,Class=PrimaryClass})||Same(a,new Tray{Window=new IntPtr(11),Pid=7,Started=4,Class=PrimaryClass})||Same(a,null))errors.Add("taskbar identity");
   if(!TrayClass(PrimaryClass)||!TrayClass(SecondaryClass)||TrayClass("CabinetWClass")||TrayClass("shell_traywnd"))errors.Add("taskbar class allowlist");
   if(!ValidNonce("11111111222233334444555555555555")||ValidNonce("not-a-guid")||ValidNonce("11111111-2222-3333-4444-555555555555"))errors.Add("guard launch nonce");
   if(TimedOut(6099,100,HeartbeatMs)||!TimedOut(6100,100,HeartbeatMs)||TimedOut(2599,100,VerifyMs)||!TimedOut(2600,100,VerifyMs))errors.Add("guard heartbeat and verification timeouts");
   try{using(var memory=MemoryMappedFile.CreateNew(null,LedgerBytes))using(var view=memory.CreateViewAccessor()){
    if(!LedgerAppend(view,a)||!Same(LedgerRead(view)[a.Window],a))errors.Add("guard ownership ledger record");
    view.Write(12,LedgerCapacity);if(LedgerAppend(view,a))errors.Add("guard ownership ledger capacity");
   }}catch(Exception ex){errors.Add("guard ownership ledger: "+ex.Message);}
   return errors.ToArray();
  }
 }
}
