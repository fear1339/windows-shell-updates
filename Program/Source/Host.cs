using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.IO;
using System.Threading;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Drawing;
using System.Web.Script.Serialization;

namespace DesktopScenes {
 public sealed class KeyDef { public string id {get;set;} public string label {get;set;} public string type {get;set;} }
 public sealed class Profile { public string id {get;set;} public string name {get;set;} public bool isGame {get;set;} public KeyDef[] keys {get;set;} }
 public sealed class Config { public string source {get;set;} public string mode {get;set;} public string manual {get;set;} public Dictionary<string,string> bindings {get;set;} public Profile[] profiles {get;set;} public string clientPrefs {get;set;} }
 public sealed class ConfigWrite { public long expectedRevision {get;set;} public Config config {get;set;} }
 public sealed class Display { public string name {get;set;} public int x{get;set;} public int y{get;set;} public int width{get;set;} public int height{get;set;} public bool primary{get;set;} public string process{get;set;} public string scene{get;set;} public bool fullscreen{get;set;} public bool isGame{get;set;} public int pid{get;set;} public int sessionSeconds{get;set;} }
 public sealed class LiveKey { public string id{get;set;} public string label{get;set;} public string value{get;set;} public bool enabled{get;set;} public string type{get;set;} }
 public sealed class Snapshot { public long time{get;set;} public long revision{get;set;} public int foreground{get;set;} public int source{get;set;} public string sourceMode{get;set;} public string mode{get;set;} public string manual{get;set;} public Display[] displays{get;set;} public string scene{get;set;} public string sceneName{get;set;} public Dictionary<string,string> metrics{get;set;} public LiveKey[] keys{get;set;} public bool happConfigured{get;set;} public SystemStatus system{get;set;} }
 static class Native {
  public delegate bool EnumProc(IntPtr h,IntPtr p);
  [StructLayout(LayoutKind.Sequential)] public struct Rect { public int L,T,R,B; }
  [StructLayout(LayoutKind.Sequential)] public struct Memory { public uint length,load; public ulong total,avail,totalPage,availPage,totalVirtual,availVirtual,availExtended; }
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb,IntPtr p);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h,out uint pid);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h,out Rect r);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h,StringBuilder s,int n);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h,StringBuilder s,int n);
  [DllImport("user32.dll",EntryPoint="GetWindowLongW")] public static extern int GetWindowLong(IntPtr h,int index);
  [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h,int attr,out int value,int size);
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle,out long kernel,out long user);
  [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref Memory m);
  [DllImport("user32.dll")] public static extern void keybd_event(byte key,byte scan,uint flags,UIntPtr extra);
  public static void Media(byte key){keybd_event(key,0,0,UIntPtr.Zero);keybd_event(key,0,2,UIntPtr.Zero);}
 }
 sealed class Host:ApplicationContext {
  const int Port=48172; static readonly string BaseDir=AppDomain.CurrentDomain.BaseDirectory;
  static readonly string DataDir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DesktopScenes");
  static readonly string ConfigPath=Path.Combine(DataDir,"profiles.json"), SessionPath=Path.Combine(DataDir,"session.json"), HappPath=Path.Combine(DataDir,"happ-path.txt"), FramePath=Path.Combine(DataDir,"presentmon-path.txt");
  static JavaScriptSerializer Json(){return new JavaScriptSerializer{MaxJsonLength=262144,RecursionLimit=32};}
  readonly string token=Guid.NewGuid().ToString("N")+Guid.NewGuid().ToString("N");
  readonly object gate=new object(); long revision=1;
  readonly NotifyIcon tray; readonly Control dispatcher; readonly TcpListener listener;
  TaskbarHotkeys hotkeys;
  readonly DesktopPreferences preferences; DesktopSurfaceManager surface; SnowOverlayManager snow; readonly TaskbarGuard taskbar=new TaskbarGuard(); System.Windows.Forms.Timer surfaceTimer; volatile int visibleDocks; volatile string frameCsv=""; 
  readonly Thread server, sampler, gpuSampler; readonly bool diagnosticMode; bool taskbarPreferenceApplied; DateTime taskbarRetryAfter=DateTime.MinValue;
  static readonly string TaskbarVisiblePath=Path.Combine(DataDir,"taskbar-visible.txt"); volatile bool running=true; volatile Snapshot snapshot; volatile Config config; volatile string happ="";
  long lastIdle,lastKernel,lastUser; bool cpuReady; int lastForeground;
  volatile Dictionary<string,string> gpu=new Dictionary<string,string>();
  Dictionary<string,Tuple<string,DateTime>> sessions=new Dictionary<string,Tuple<string,DateTime>>();
  readonly Dictionary<string,string> builtIns = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase) {
   {"cs2.exe","cs2"},{"valorant-win64-shipping.exe","valorant"},{"rainbowsix.exe","r6"},{"overwatch.exe","overwatch"},{"fortniteclient-win64-shipping.exe","fortnite"},{"r5apex.exe","apex"},{"cod.exe","warzone"},{"tslgame.exe","pubg"},{"bf2042.exe","battlefield"},{"gta5.exe","gta5"},{"gta5_enhanced.exe","gta5"},{"rdr2.exe","rdr2"},{"cyberpunk2077.exe","cyberpunk"},{"hogwartslegacy.exe","hogwarts"},{"forzahorizon5.exe","forzahorizon"},{"forzamotorsport.exe","forzamotorsport"},{"acc.exe","assetto"},{"rocketleague.exe","rocketleague"},{"dota2.exe","dota2"},{"league of legends.exe","lol"},{"civilizationvi.exe","civilization"},{"terraria.exe","terraria"},{"rustclient.exe","rust"},{"dayz_x64.exe","dayz"},{"arkascended.exe","ark"},{"shooterGame.exe","ark"},{"eurotrucks2.exe","ets2"},{"flightsimulator.exe","msfs"},{"eldenring.exe","eldenring"},{"bg3.exe","bg3"},{"bg3_dx11.exe","bg3"},{"diablo iv.exe","diablo4"},{"witcher3.exe","witcher3"},{"steam.exe","steam"},{"remoteplay.exe","remote"},{"photoshop.exe","photoshop"},{"figma.exe","figma"},{"excel.exe","excel"},{"winword.exe","word"},{"powerpnt.exe","powerpoint"},{"code.exe","vscode"},{"chrome.exe","browser"},{"msedge.exe","browser"},{"firefox.exe","browser"},{"opera.exe","browser"},{"brave.exe","browser"},{"obs64.exe","obs"},{"discord.exe","discord"},{"spotify.exe","music"},{"explorer.exe","explorer"},{"happ.exe","happ"},{"systemsettings.exe","settings"}
  };
  static readonly HashSet<string> Supported=new HashSet<string>{"home","open_game_library","open_game","open_explorer","audio","mic","network","wifi","vpn","music","next_track","prev_track","volume_up","volume_down","monitor1","monitor2","open_browser","output_mute","time_settings","open_custom_explorer","open_launcher","open_search","mode_game","mode_design","mode_work","mode_dev","mode_media","mode_desktop","snow"};
  static bool IsActionMapped(string id){return Supported.Contains(id)||WindowsActions.Supports(id);}
  public Host(bool diagnosticMode){
   this.diagnosticMode=diagnosticMode;
   Directory.CreateDirectory(DataDir);
   preferences=new DesktopPreferences(Path.Combine(DataDir,"desktop-preferences.json"));
   config=ReadConfig(ConfigPath)??ReadConfig(Path.Combine(BaseDir,"default-config.json"));
   if(config==null)throw new InvalidOperationException("Invalid default profile file.");
   try{if(File.Exists(HappPath))happ=File.ReadAllText(HappPath).Trim();}catch{}
   try{if(File.Exists(FramePath))frameCsv=File.ReadAllText(FramePath).Trim();}catch{}
   listener=new TcpListener(IPAddress.Loopback,Port); listener.Start(8);
   try{File.WriteAllText(SessionPath,Json().Serialize(new{port=Port,token=token}),new UTF8Encoding(false));}catch{listener.Stop();throw;}
   dispatcher=new Control(); dispatcher.CreateControl(); var h=dispatcher.Handle;
   tray=new NotifyIcon{Icon=SystemIcons.Application,Text="Windows · desktop scenes",Visible=true};
   var menu=new ContextMenuStrip();menu.Items.Add("Открыть панель",null,(s,e)=>OpenPanel());menu.Items.Add("Выбрать HAPP.exe",null,(s,e)=>ChooseHapp());menu.Items.Add("Открыть HAPP",null,(s,e)=>{if(!LaunchHapp())ChooseHapp();});menu.Items.Add("Выбрать источник FPS (CSV)",null,(s,e)=>ChooseFrames());menu.Items.Add("Отключить источник FPS",null,(s,e)=>ClearFrames());menu.Items.Add("Штатная панель Windows: показать / скрыть",null,(s,e)=>RunSurfaceAction("toggle_taskbar"));menu.Items.Add("Выход",null,(s,e)=>ExitThread());tray.ContextMenuStrip=menu;tray.DoubleClick+=(s,e)=>OpenPanel();
   surface=new DesktopSurfaceManager(preferences.Get,SaveNativePrefs,RunSurfaceAction,OpenPanelRoute,ChooseWallpaper,ChooseHapp);
   snow=new SnowOverlayManager(Log);
   if(!diagnosticMode)try{hotkeys=new TaskbarHotkeys(HandleTaskbarHotkey,Log);}catch(Exception ex){Log("Taskbar hotkeys: "+ex.Message);}
   surfaceTimer=new System.Windows.Forms.Timer{Interval=500};surfaceTimer.Tick+=(sender,args)=>RefreshNative();surfaceTimer.Start();
   server=new Thread(Serve){IsBackground=true,Name="Local bridge"};sampler=new Thread(SampleLoop){IsBackground=true,Name="System telemetry"};gpuSampler=new Thread(GpuLoop){IsBackground=true,Name="GPU telemetry"};server.Start();gpuSampler.Start();sampler.Start();
  }
  Config ReadConfig(string path){try{if(!File.Exists(path)||new FileInfo(path).Length>262144)return null;var c=Json().Deserialize<Config>(File.ReadAllText(path));return Valid(c)?c:null;}catch{return null;}}
  static bool Valid(Config c){
   if(c==null||c.profiles==null||c.profiles.Length<1||c.profiles.Length>160||!new[]{"auto","0","1"}.Contains(c.source)||!new[]{"auto","manual"}.Contains(c.mode)||c.bindings==null||c.bindings.Count>160||(c.clientPrefs!=null&&c.clientPrefs.Length>80000))return false;
   var ids=new HashSet<string>();foreach(var p in c.profiles){if(p==null||!ValidId(p.id)||!ids.Add(p.id)||String.IsNullOrWhiteSpace(p.name)||p.name.Length>80||p.name.Any(Char.IsControl)||p.keys==null||p.keys.Length!=15)return false;foreach(var k in p.keys){if(k==null||!ValidId(k.id)||String.IsNullOrWhiteSpace(k.label)||k.label.Length>80||k.label.Any(Char.IsControl)||!(k.type=="action"||k.type=="metric"))return false;}}
   if(c.clientPrefs!=null){try{if(!(Json().DeserializeObject(c.clientPrefs) is Dictionary<string,object>))return false;}catch{return false;}}
   if(!ids.Contains("desktop")||!ids.Contains("game")||!ids.Contains(c.manual))return false;
   var used=new HashSet<string>(StringComparer.OrdinalIgnoreCase);foreach(var b in c.bindings){if(!ids.Contains(b.Key)||!ValidExe(b.Value)||!used.Add(b.Value))return false;}return true;
  }
  static bool ValidId(string v){return v!=null&&v.Length>0&&v.Length<=64&&v.All(c=>c>='a'&&c<='z'||c>='0'&&c<='9'||c=='_');}
  static bool ValidExe(string v){return !String.IsNullOrEmpty(v)&&v.Length<=120&&v.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)&&v.IndexOfAny(new[]{'/','\\',':','?','*','"','<','>','|'})<0&&!v.Any(Char.IsControl);}
  bool SaveConfig(Config c){if(!Valid(c))return false;lock(gate){string temp=ConfigPath+".tmp";File.WriteAllText(temp,Json().Serialize(c),new UTF8Encoding(false));if(File.Exists(ConfigPath))File.Replace(temp,ConfigPath,null);else File.Move(temp,ConfigPath);config=c;revision++;}return true;}
  string Url(){return "http://127.0.0.1:"+Port+"/#"+token;}
  void OpenPanel(){OpenPanelRoute("/settings");}
  void OpenGames(){OpenPanelRoute("/games");}
  void OpenPanelRoute(string route){try{string edge=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),"Microsoft","Edge","Application","msedge.exe");if(File.Exists(edge))Process.Start(edge,"--app="+Url()+route);else Process.Start(Url()+route);}catch(Exception e){MessageBox.Show(e.Message);}}
  void ChooseHapp(){using(var dialog=new OpenFileDialog{Title="Выберите установленный HAPP.exe",Filter="HAPP executable (*.exe)|*.exe",CheckFileExists=true}){if(dialog.ShowDialog()!=DialogResult.OK)return;if(!String.Equals(Path.GetFileName(dialog.FileName),"happ.exe",StringComparison.OrdinalIgnoreCase)){MessageBox.Show("Выберите именно happ.exe.");return;}try{File.WriteAllText(HappPath,dialog.FileName,new UTF8Encoding(false));happ=dialog.FileName;}catch(Exception e){MessageBox.Show(e.Message);}}}
  bool LaunchHapp(){try{if(!File.Exists(happ))return false;Process.Start(happ);return true;}catch{return false;}}
  protected override void ExitThreadCore(){running=false;if(hotkeys!=null){hotkeys.Dispose();hotkeys=null;}if(surfaceTimer!=null){surfaceTimer.Stop();surfaceTimer.Dispose();}taskbar.Dispose();if(snow!=null)snow.Dispose();if(surface!=null)surface.Dispose();try{listener.Stop();}catch{}try{File.Delete(SessionPath);}catch{}tray.Visible=false;tray.Dispose();dispatcher.Dispose();base.ExitThreadCore();}
  protected override void Dispose(bool disposing){if(disposing){if(hotkeys!=null){hotkeys.Dispose();hotkeys=null;}taskbar.Dispose();}base.Dispose(disposing);}
  void Post(Action a){if(!running)return;try{dispatcher.BeginInvoke(a);}catch{}}
  void HandleTaskbarHotkey(string id){
   if(!running||surface==null)return;var screen=Screen.FromPoint(Cursor.Position);if(screen==null||!surface.HasVisibleDock(screen.DeviceName))return;
   switch(id){case "start":surface.ToggleLauncher(screen.DeviceName);break;case "search":surface.ToggleSearch(screen.DeviceName);break;case "files":surface.OpenFiles(screen.DeviceName);break;case "quick":surface.ToggleQuickPanel(screen.DeviceName,false);break;}
  }
  bool RunSurfaceAction(string id){
   if(id=="show_native_taskbar"){
    if(taskbar.Requested)return RunSurfaceAction("toggle_taskbar");
    taskbarPreferenceApplied=true;
    if(!diagnosticMode)try{File.WriteAllText(TaskbarVisiblePath,"visible",new UTF8Encoding(false));}catch(Exception ex){Log("Taskbar preference: "+ex.Message);return false;}
    return true;
   }
   if(id=="windows_notifications")return TaskbarHotkeys.OpenWindowsNotifications();
   if(id=="windows_notification_settings"){try{Process.Start("ms-settings:notifications");return true;}catch{return false;}}
   if(id=="windows_bluetooth"){try{Process.Start("ms-settings:bluetooth");return true;}catch{return false;}}
   if(id=="toggle_taskbar"){
    string error;bool current;
    current=taskbar.Requested;
    if(!current&&visibleDocks<=0){MessageBox.Show("Сначала включите нашу рабочую панель.","Панель Windows");return false;}
    if(!taskbar.SetForSession(!current,out error)){MessageBox.Show(error,"Панель Windows",MessageBoxButtons.OK,MessageBoxIcon.Information);return false;}
    taskbarPreferenceApplied=true;
    if(!diagnosticMode)try{if(current)File.WriteAllText(TaskbarVisiblePath,"visible",new UTF8Encoding(false));else if(File.Exists(TaskbarVisiblePath))File.Delete(TaskbarVisiblePath);}catch(Exception ex){MessageBox.Show("Панель переключена на этот сеанс, но сохранить выбор не удалось: "+ex.Message,"Панель Windows");}
    return true;
   }
   if(id=="exit_surface"){Post(ExitThread);return true;}
   return RunKey(id);
  }
  bool RunKey(string id){return RunKey(id,null);}
  bool RunKey(string id,string targetDevice){if(!IsActionMapped(id))return false;try{if(WindowsActions.Supports(id))return WindowsActions.TryExecute(id);switch(id){
    case "snow":return ToggleMonitorSnow(targetDevice??PreferredDevice());
    case "home":Post(OpenPanel);return true;
    case "mode_game":case "mode_design":case "mode_work":case "mode_dev":case "mode_media":case "mode_desktop":
     return SetMonitorMode(targetDevice??PreferredDevice(),id=="mode_dev"?"work":id.Substring(5));
    case "open_game_library":case "open_game":Post(OpenGames);return true;
    case "open_explorer":Process.Start("explorer.exe");return true;
    case "open_browser":Process.Start("microsoft-edge:about:blank");return true;
    case "mic":return SystemServices.ToggleMic();
    case "output_mute":return SystemServices.ToggleOutputMute();
    case "time_settings":Process.Start("ms-settings:dateandtime");return true;
    case "open_custom_explorer":Post(()=>surface.OpenFiles(targetDevice??PreferredDevice()));return true;
    case "open_launcher":Post(()=>surface.OpenLauncher(targetDevice??PreferredDevice()));return true;
    case "open_search":Post(()=>surface.OpenSearch(targetDevice??PreferredDevice()));return true;
    case "audio":Process.Start("ms-settings:sound");return true;
    case "network":Process.Start("ms-settings:network-status");return true;
    case "wifi":Process.Start("ms-settings:network-wifi");return true;
    case "vpn":return LaunchHapp();
    case "music":Native.Media(0xB3);return true;
    case "next_track":Native.Media(0xB0);return true;
    case "prev_track":Native.Media(0xB1);return true;
    case "volume_up":Native.Media(0xAF);return true;
    case "volume_down":Native.Media(0xAE);return true;
    case "monitor1":case "monitor2": lock(gate){var c=config;c=new Config{bindings=c.bindings,profiles=c.profiles,mode=c.mode,manual=c.manual,clientPrefs=c.clientPrefs,source=id=="monitor1"?"0":"1"};return SaveConfig(c);}
   }}catch{}return false;}
  bool ToggleMonitorSnow(string device){if(!Connected(device))return false;for(int i=0;i<2;i++){var p=preferences.Get(device);p.snow=!p.snow;long rev;int code=preferences.Save(device,p,p.revision,out rev);if(code==200)return true;if(code!=409)return false;}return false;}
  bool SetMonitorMode(string device,string mode){if(!Connected(device))return false;for(int i=0;i<2;i++){var p=preferences.Get(device);p.mode=mode;long rev;int code=preferences.Save(device,p,p.revision,out rev);if(code==200)return true;if(code!=409)return false;}return false;}
  string PreferredDevice(){var snap=snapshot;if(snap!=null&&snap.displays.Length>0){int i=Math.Max(0,Math.Min(snap.foreground,snap.displays.Length-1));return snap.displays[i].name;}var primary=Screen.PrimaryScreen;return primary==null?"":primary.DeviceName;}
  bool Connected(string device){if(!DesktopPreferences.ValidDevice(device))return false;var snap=snapshot;return snap!=null&&Math.Abs((DateTime.UtcNow-new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalMilliseconds-snap.time)<=6000&&snap.displays.Any(d=>String.Equals(d.name,device,StringComparison.OrdinalIgnoreCase))&&Screen.AllScreens.Any(screen=>String.Equals(screen.DeviceName,device,StringComparison.OrdinalIgnoreCase));}
  void RefreshNative(){
   if(!running)return;var current=snapshot;if(current==null){if(visibleDocks>0)taskbar.Pulse();return;}
   var age=(DateTime.UtcNow-new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalMilliseconds-current.time;
   var displays=age<0||age>6000?new Display[0]:current.displays;
   RefreshDocks(displays,current.system);
   try{snow.Refresh(displays,preferences.Get);}catch(Exception ex){Log("Snow refresh: "+ex.Message);}
  }
  void RefreshDocks(Display[] displays,SystemStatus status){
   if(!running)return;
   try{surface.Refresh(displays,status);visibleDocks=surface.VisibleDocks;
    // The guard only receives a heartbeat while our replacement is visible.
    // If all docks disappear, return control to Windows; if a dock comes back
    // normally, the preference can apply again. Lost/stale telemetry or an
    // emergency-hotkey stop instead requires a new explicit request.
    if(visibleDocks>0)taskbar.Pulse();
    if(!diagnosticMode){
     var now=DateTime.UtcNow;
     if(taskbar.Requested&&visibleDocks==0){
      if(taskbar.RestoreSession()){taskbarPreferenceApplied=displays==null||displays.Length==0;taskbarRetryAfter=now.AddSeconds(1);}
     }else if(!taskbarPreferenceApplied&&visibleDocks>0&&!taskbar.Running&&now>=taskbarRetryAfter){
      taskbarPreferenceApplied=true;
      string error;if(!File.Exists(TaskbarVisiblePath)&&!taskbar.SetForSession(true,out error))Log("Taskbar guard: "+error);
     }
    }
   }catch(Exception ex){Log("Native surface: "+ex.Message);}
  }
  void SaveNativePrefs(string device,DesktopMonitorPrefs p){if(!Connected(device))throw new InvalidOperationException("Дисплей отключён или состояние устарело.");long current;int code=preferences.Save(device,p,p.revision,out current);if(code!=200)throw new InvalidOperationException("Настройки дисплея изменились. Откройте панель заново.");}
  void ChooseWallpaper(string device){if(!Connected(device))return;using(var dialog=new OpenFileDialog{Title="Обои для "+device,Filter="Изображения (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp",CheckFileExists=true,Multiselect=false}){if(dialog.ShowDialog()!=DialogResult.OK)return;string error;if(!SystemServices.TryWallpaper(device,dialog.FileName,out error)){MessageBox.Show(error??"Windows не приняла изображение.");return;}try{preferences.SaveWallpaper(device,dialog.FileName);}catch(Exception ex){MessageBox.Show("Обои применены, но запись настройки не удалась: "+ex.Message);}}}
  void ChooseFrames(){using(var dialog=new OpenFileDialog{Title="Выберите CSV-файл, который обновляет PresentMon",Filter="PresentMon CSV (*.csv)|*.csv",CheckFileExists=true,Multiselect=false}){if(dialog.ShowDialog()!=DialogResult.OK)return;try{string path=Path.GetFullPath(dialog.FileName);if(path.StartsWith(@"\\")||!String.Equals(Path.GetExtension(path),".csv",StringComparison.OrdinalIgnoreCase)){MessageBox.Show("Выберите локальный CSV-файл.");return;}File.WriteAllText(FramePath,path,new UTF8Encoding(false));frameCsv=path;}catch(Exception ex){MessageBox.Show(ex.Message);}}}
  void ClearFrames(){try{if(File.Exists(FramePath))File.Delete(FramePath);frameCsv="";}catch(Exception ex){MessageBox.Show(ex.Message);}}
  bool RunNative(NativeAction req){if(req==null||String.IsNullOrEmpty(req.id))return false;string dev=String.IsNullOrEmpty(req.device)?PreferredDevice():req.device;
   if(!String.IsNullOrEmpty(req.device)&&!Connected(dev))return false;
   switch(req.id){
    case "open_launcher":if(!Connected(dev))return false;Post(()=>surface.OpenLauncher(dev));return true;
    case "open_search":if(!Connected(dev))return false;Post(()=>surface.OpenSearch(dev));return true;
    case "open_custom_explorer":if(!Connected(dev))return false;Post(()=>surface.OpenFiles(dev));return true;
    case "choose_wallpaper":if(!Connected(dev))return false;Post(()=>ChooseWallpaper(dev));return true;
    case "choose_happ":Post(ChooseHapp);return true;
    case "choose_frames":Post(ChooseFrames);return true;
    case "clear_frames":Post(ClearFrames);return true;
    case "volume_set":return req.value.HasValue&&req.value.Value>=0&&req.value.Value<=100&&SystemServices.SetVolume(req.value.Value);
    case "open_panel":Post(OpenPanel);return true;
    case "open_explorer":case "vpn":case "network":case "wifi":case "audio":case "output_mute":case "mic":case "volume_up":case "volume_down":case "time_settings":return RunKey(req.id);
    default:return false;
   }
  }
  void DesktopStatus(Stream stream){var snap=snapshot;if(snap==null||snap.system==null||Math.Abs((DateTime.UtcNow-new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalMilliseconds-snap.time)>6000){J(stream,503,new{error="warming_up"});return;}var selected=preferences.Snapshot(snap.displays.Select(d=>d.name));string frameStatus; if(!snap.metrics.TryGetValue("frame_source",out frameStatus))frameStatus=String.IsNullOrEmpty(frameCsv)?"Не настроено":"Ожидание игровой сцены";
   J(stream,200,new{revision=selected.revision,monitors=selected.monitors,system=snap.system,happConfigured=snap.happConfigured,capabilities=new{nativeDock=surface!=null,nativeExplorer=surface!=null,snow=snow!=null,snowMeasured=snow!=null&&snow.HasMeasuredPresentations,snowRenderStatus=snow==null?"Unavailable":snow.RenderDiagnostics,snowDisplays=snow==null?new SnowDisplayStatus[0]:snow.DisplayStatuses,presentMonConfigured=!String.IsNullOrEmpty(frameCsv),presentMonStatus=frameStatus,vpnToggle=false,realDesktop=true}});
  }
  static FeatureCheck Result(string name,string status,string msg){return new FeatureCheck{name=name,status=status,message=msg};}
  static FeatureCheck ModelCheck(string name,Func<string[]> test){try{string[] errors=test();return Result(name,errors.Length==0?"PASS":"FAIL",errors.Length==0?"Deterministic internal test passed":String.Join("; ",errors));}catch(Exception ex){return Result(name,"FAIL",ex.GetType().Name+": "+ex.Message);}}
  FeatureCheck[] DiagnosticChecks(){var list=new List<FeatureCheck>();var snap=snapshot;
   list.Add(ModelCheck("Per-monitor preferences / validation / CAS",DesktopPreferences.SelfTest));
   list.Add(ModelCheck("Snow particle physics",SnowOverlayManager.SelfTest));
   list.Add(ModelCheck("PresentMon CSV parser",FrameTelemetry.SelfTest));
   list.Add(ModelCheck("Native launcher / file sorting logic",DesktopSurfaceManager.SelfTest));
   list.Add(ModelCheck("Native dock icons / column weights",DesktopSurfaceManager.DockSelfTest));
   list.Add(ModelCheck("Native modern UI geometry / glyph rendering / outside press",DesktopSurfaceManager.ModernUiSelfTest));
   list.Add(ModelCheck("Windows taskbar auto-hide state mask",TaskbarAutoHide.SelfTest));
   list.Add(ModelCheck("Taskbar guard identity, nonce and timeout logic",TaskbarGuard.SelfTest));
   bool fullyHidden;bool visibilityKnown=TaskbarGuard.TryGet(out fullyHidden);list.Add(Result("Windows taskbar HWND visibility (read only)",visibilityKnown?"PASS":"SKIP",visibilityKnown?(fullyHidden?"All detected Explorer taskbars hidden":"One or more Explorer taskbars visible"):"No verified Explorer taskbars found"));
   list.Add(ModelCheck("Installed application launcher allowlist",WindowsActions.SelfTest));
   bool hidden;bool taskbarKnown=TaskbarAutoHide.TryGet(out hidden);list.Add(Result("Windows taskbar auto-hide (read only)",taskbarKnown?"PASS":"SKIP",taskbarKnown?(hidden?"Enabled":"Disabled"):"Explorer taskbar not available"));
   list.Add(Result("Profile configuration",Valid(config)?"PASS":"FAIL",config.profiles.Length+" profiles"));
   foreach(var profile in config.profiles){var actions=profile.keys.Where(k=>k.type=="action").ToArray();var pending=actions.Where(k=>!IsActionMapped(k.id)).Select(k=>k.id).Distinct().ToArray();if(pending.Length>0)list.Add(Result("Stream Deck command coverage: "+profile.name,"SKIP",(actions.Length-actions.Count(k=>!IsActionMapped(k.id)))+"/"+actions.Length+" mapped action slots; unsupported: "+String.Join(", ",pending)));}
   list.Add(Result("Native display detection",snap!=null&&snap.displays.Length>0?"PASS":"SKIP",snap==null?"No sample":"Detected "+snap.displays.Length+" display(s)"));
   list.Add(Result("Native dock windows",visibleDocks>0?"PASS":"SKIP",visibleDocks+" visible dock(s); rendering quality not measured"));
   list.Add(Result("CoreAudio playback read",snap!=null&&snap.system!=null&&snap.system.volume.HasValue?"PASS":"SKIP","Read-only endpoint observation; no volume changed"));
   list.Add(Result("CoreAudio capture mute read",snap!=null&&snap.system!=null&&snap.system.micMuted.HasValue?"PASS":"SKIP","Read-only endpoint observation; no mic changed"));
   list.Add(Result("Local network",snap!=null&&snap.system!=null&&snap.system.network!="Недоступно"?"PASS":"SKIP","Network adapter state, not internet reachability"));
   list.Add(Result("Battery devices",snap!=null&&snap.system!=null&&snap.system.batteries.Any(b=>b.percent.HasValue)?"PASS":"SKIP","Only Windows-reported battery values"));
   list.Add(Result("NVIDIA sensors",snap!=null&&snap.metrics.ContainsKey("gpu")?"PASS":"SKIP","Requires NVIDIA driver and nvidia-smi"));
   list.Add(Result("Wallpaper API",snap!=null&&snap.system!=null&&snap.system.wallpaperAvailable?"PASS":"SKIP","Capability only, no wallpaper changed"));
   list.Add(Result("Live PresentMon",snap!=null&&snap.metrics.ContainsKey("fps")?"PASS":"SKIP","Requires fresh CSV for selected process"));
   list.Add(Result("HAPP and physical Stream Deck","SKIP","Physical or externally installed software; not exercised automatically"));
   list.Add(Result("Native snow rendering / API presentation observation",snow!=null&&snow.HasMeasuredPresentations?"PASS":"SKIP",snow==null?"Overlay unavailable":snow.RenderDiagnostics));
   list.Add(Result("Native snow visual quality / actual display FPS","SKIP","API presentations are not monitor FPS; inspect the Sandbox visually"));
   list.Add(Result("Per-monitor wallpaper application","SKIP","User images and OS change require explicit interaction"));
   return list.ToArray();
  }
  string Scene(Config c,string exe,bool full){if(String.IsNullOrEmpty(exe))return "desktop";foreach(var x in c.bindings)if(String.Equals(x.Value,exe,StringComparison.OrdinalIgnoreCase))return x.Key;string id;if(builtIns.TryGetValue(exe,out id)&&c.profiles.Any(p=>p.id==id))return id;return full?"game":"desktop";}
  Display[] Displays(Config c,out int foreground){
   var screens=Screen.AllScreens.OrderByDescending(s=>s.Primary).ThenBy(s=>s.Bounds.X).ThenBy(s=>s.Bounds.Y).ToArray();
   var result=screens.Select(s=>new Display{name=s.DeviceName,x=s.Bounds.X,y=s.Bounds.Y,width=s.Bounds.Width,height=s.Bounds.Height,primary=s.Primary,process="",scene="desktop"}).ToArray();
   var found=new bool[result.Length];int focused=-1;IntPtr fg=Native.GetForegroundWindow();uint self=(uint)Process.GetCurrentProcess().Id;
   Native.EnumWindows(delegate(IntPtr h,IntPtr p){try{
    if(!Native.IsWindowVisible(h)||Native.IsIconic(h)||(Native.GetWindowLong(h,-20)&0x80)!=0)return true;
    int cloak=0;if(Native.DwmGetWindowAttribute(h,14,out cloak,4)==0&&cloak!=0)return true;
    var cls=new StringBuilder(128);Native.GetClassName(h,cls,cls.Capacity);string klass=cls.ToString();
    if(klass=="Shell_TrayWnd"||klass=="Shell_SecondaryTrayWnd"||klass=="Progman"||klass=="WorkerW")return true;
    Native.Rect r;if(!Native.GetWindowRect(h,out r)||r.R-r.L<100||r.B-r.T<80)return true;
    uint pid;Native.GetWindowThreadProcessId(h,out pid);if(pid==0)return true;
    bool customExplorer=false;string exe;
    if(pid==self){var name=new StringBuilder(256);Native.GetWindowText(h,name,name.Capacity);customExplorer=name.ToString()=="DesktopScenes · Проводник";if(!customExplorer)return true;exe="explorer.exe";}
    else using(var pr=Process.GetProcessById((int)pid)){exe=pr.ProcessName.ToLowerInvariant()+".exe";}
    if(!customExplorer&&exe=="explorer.exe"&&klass!="CabinetWClass"&&klass!="ExploreWClass")return true;
    if(exe=="msedge.exe"||exe=="chrome.exe"||exe=="firefox.exe"){var title=new StringBuilder(256);Native.GetWindowText(h,title,title.Capacity);if(title.ToString().Contains("Концепция рабочего пространства"))return true;}
    var rect=Rectangle.FromLTRB(r.L,r.T,r.R,r.B);int ix=-1;long area=0;
    for(int j=0;j<screens.Length;j++){var inter=Rectangle.Intersect(screens[j].Bounds,rect);long a=(long)inter.Width*inter.Height;if(a>area){area=a;ix=j;}}
    if(ix<0)return true; if(h==fg)focused=ix;
    if(found[ix]&&h!=fg)return true;var b=screens[ix].Bounds;bool full=exe!="explorer.exe"&&r.L<=b.Left+8&&r.T<=b.Top+8&&r.R>=b.Right-8&&r.B>=b.Bottom-8;
    result[ix].process=exe;result[ix].pid=(int)pid;result[ix].fullscreen=full;result[ix].scene=customExplorer?"explorer":Scene(c,exe,full);result[ix].isGame=c.profiles.Any(pf=>pf.id==result[ix].scene&&pf.isGame);found[ix]=true;
   }catch{} return true;},IntPtr.Zero);
   if(focused<0&&fg!=IntPtr.Zero){var fc=new StringBuilder(128);Native.GetClassName(fg,fc,fc.Capacity);if(new[]{"Progman","WorkerW","Shell_TrayWnd","Shell_SecondaryTrayWnd"}.Contains(fc.ToString())){var point=Cursor.Position;for(int i=0;i<screens.Length;i++)if(screens[i].Bounds.Contains(point)){focused=i;break;}}}
   foreground=focused>=0?focused:Math.Min(lastForeground,Math.Max(0,result.Length-1));lastForeground=foreground;
   var now=DateTime.UtcNow;foreach(var d in result){Tuple<string,DateTime> s;string key=d.process+"|"+d.scene;if(!sessions.TryGetValue(d.name,out s)||s.Item1!=key){s=Tuple.Create(key,now);sessions[d.name]=s;}d.sessionSeconds=(int)Math.Max(0,(now-s.Item2).TotalSeconds);}
   return result;
  }
  static string Percent(double d){return Math.Round(Math.Max(0,Math.Min(100,d))).ToString(System.Globalization.CultureInfo.InvariantCulture)+"%";}
  Dictionary<string,string> Metrics(){
   var m=new Dictionary<string,string>();long idle,kernel,user;
   if(Native.GetSystemTimes(out idle,out kernel,out user)){long total=kernel-lastKernel+user-lastUser; if(cpuReady&&total>0)m["cpu"]=Percent(100.0*(total-(idle-lastIdle))/total);cpuReady=true;lastIdle=idle;lastKernel=kernel;lastUser=user;}
   var mem=new Native.Memory{length=(uint)Marshal.SizeOf(typeof(Native.Memory))};if(Native.GlobalMemoryStatusEx(ref mem))m["ram"]=mem.load+"%";
   foreach(var x in gpu)m[x.Key]=x.Value;
   try{m["net_state"]=System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable()?"Сеть есть":"Нет сети";}catch{}
   try{var battery=SystemInformation.PowerStatus;if((battery.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery)==0&&battery.BatteryChargeStatus!=BatteryChargeStatus.Unknown&&battery.BatteryLifePercent>=0&&battery.BatteryLifePercent<=1)m["system_battery"]=Percent(battery.BatteryLifePercent*100);}catch{}
   return m;
  }
  Dictionary<string,string> ReadGpu(){
   var values=new Dictionary<string,string>();
   try{string sys=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"nvidia-smi.exe");string legacy=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"NVIDIA Corporation","NVSMI","nvidia-smi.exe");string exe=File.Exists(sys)?sys:File.Exists(legacy)?legacy:null;if(exe==null)return values;
    var psi=new ProcessStartInfo(exe,"--query-gpu=utilization.gpu,temperature.gpu,memory.used,memory.total,power.draw --format=csv,noheader,nounits"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true};
    using(var pr=Process.Start(psi)){if(!pr.WaitForExit(1500)){try{pr.Kill();}catch{}return values;}if(pr.ExitCode!=0)return values;string first=pr.StandardOutput.ReadLine();if(first==null)return values;var a=first.Split(',');if(a.Length!=5)return values;double n,u,t;var ci=System.Globalization.CultureInfo.InvariantCulture;
     if(Double.TryParse(a[0],System.Globalization.NumberStyles.Float,ci,out n))values["gpu"]=Percent(n);
     if(Double.TryParse(a[1],System.Globalization.NumberStyles.Float,ci,out n))values["gput"]=n.ToString(ci)+"°C";
     if(Double.TryParse(a[2],System.Globalization.NumberStyles.Float,ci,out u)&&Double.TryParse(a[3],System.Globalization.NumberStyles.Float,ci,out t)&&t>0)values["vram"]=Percent(100*u/t);
     if(Double.TryParse(a[4],System.Globalization.NumberStyles.Float,ci,out n))values["power"]=Math.Round(n).ToString(ci)+" Вт";
    }
   }catch{}return values;
  }
  void GpuLoop(){while(running){gpu=ReadGpu();for(int i=0;i<8&&running;i++)Thread.Sleep(500);}}
  void SampleLoop(){bool initialDockPosted=false;while(running){try{Config c;long rev;lock(gate){c=config;rev=revision;}int fg;var ds=Displays(c,out fg);if(!initialDockPosted&&ds.Length>0){initialDockPosted=true;Post(()=>RefreshDocks(ds,null));}int src=c.source=="auto"?fg:Math.Min(Int32.Parse(c.source),Math.Max(0,ds.Length-1));string id=c.mode=="manual"?c.manual:ds.Length>0?ds[src].scene:"desktop";var p=c.profiles.FirstOrDefault(x=>x.id==id)??c.profiles.First(x=>x.id=="desktop");var m=Metrics();var system=SystemServices.Read();if(ds.Length>src&&p.isGame&&ds[src].isGame&&(p.id=="game"||p.id==ds[src].scene)){foreach(var v in FrameTelemetry.Read(frameCsv,ds[src].process,ds[src].pid))m[v.Key]=v.Value;}if(ds.Length>src&&ds[src].process!="")m["session"]=TimeSpan.FromSeconds(ds[src].sessionSeconds).ToString(@"hh\:mm\:ss");
    var keys=p.keys.Select(k=>{string value=null;bool ok=k.type!="metric"&&IsActionMapped(k.id)&&!(k.id=="vpn"&&!File.Exists(happ))&&(!WindowsActions.Supports(k.id)||WindowsActions.Available(k.id));if(k.type=="metric"){if(!m.TryGetValue(k.id,out value))value="—";}else if(k.id=="vpn")value=ok?"Открыть":"Указать EXE";else if(k.id=="snow"&&ds.Length>src){value=preferences.Get(ds[src].name).snow?"Вкл":"Выкл";}else if(WindowsActions.Supports(k.id))value=ok?"Открыть":"Не найдено";else if(k.id=="mic"){ok=system.micMuted.HasValue;value=ok?(system.micMuted.Value?"Выкл":"Вкл"):"—";}else if(k.id=="output_mute"){ok=system.outputMuted.HasValue;value=ok?(system.outputMuted.Value?"Выкл":"Вкл"):"—";}else if(k.id=="audio"&&system.volume.HasValue)value=system.volume.Value+"%";else if(!ok)value="—";return new LiveKey{id=k.id,label=k.id=="home"?"Панель":k.label,type=k.type,value=value??"",enabled=ok};}).ToArray();
    lock(gate){if(rev==revision)snapshot=new Snapshot{time=(long)(DateTime.UtcNow-new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalMilliseconds,foreground=fg,revision=rev,source=src,sourceMode=c.source,mode=c.mode,manual=c.manual,displays=ds,scene=p.id,sceneName=p.name,metrics=m,keys=keys,happConfigured=File.Exists(happ),system=system};}
   }catch(Exception ex){Log(ex.Message);}Thread.Sleep(1000);}}
  internal static void Log(string txt){try{var p=Path.Combine(DataDir,"host.log");if(File.Exists(p)&&new FileInfo(p).Length>65536)File.Delete(p);File.AppendAllText(p,DateTime.Now.ToString("s")+" "+txt+Environment.NewLine);}catch{}}
  void Serve(){while(running){try{using(var client=listener.AcceptTcpClient()){client.ReceiveTimeout=2000;client.SendTimeout=2000;try{Handle(client.GetStream());}catch{}}}catch(SocketException){if(!running)return;}catch(Exception e){Log(e.Message);}}}
  static void Reply(Stream s,int code,string type,byte[] body){string reason=code==200?"OK":code==403?"Forbidden":code==404?"Not Found":code==409?"Conflict":code==503?"Unavailable":"Bad Request";byte[] hdr=Encoding.ASCII.GetBytes("HTTP/1.1 "+code+" "+reason+"\r\nContent-Type: "+type+"\r\nContent-Length: "+body.Length+"\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nContent-Security-Policy: default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; connect-src 'self'; font-src data:; base-uri 'none'; frame-ancestors 'none'\r\nX-Frame-Options: DENY\r\nConnection: close\r\n\r\n");s.Write(hdr,0,hdr.Length);s.Write(body,0,body.Length);}
  static void J(Stream s,int code,object data){Reply(s,code,"application/json; charset=utf-8",Encoding.UTF8.GetBytes(Json().Serialize(data)));}
  const int MaxRequestBody=262144;
  static bool BodyLength(Dictionary<string,string> headers,out int length){
   string value;length=0;
   return headers.TryGetValue("Content-Length",out value)&&Int32.TryParse(value,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out length)&&length>=0&&length<=MaxRequestBody;
  }
  // The same absolute deadline covers both header and body, including discarded bytes.
  // Never deserialize a rejected request. Reading its bounded body prevents a TCP reset
  // (closing a socket with unread receive data can discard the 403 response).
  static bool ReadFixedBody(Stream s,Stopwatch deadline,int length,byte[] destination){
   byte[] buffer=destination??new byte[Math.Min(4096,Math.Max(1,length))];
   int at=0;
   while(at<length){
    if(deadline.ElapsedMilliseconds>=2500)return false;
    s.ReadTimeout=(int)Math.Max(1,2500-deadline.ElapsedMilliseconds);
    int read=s.Read(buffer,destination==null?0:at,Math.Min(destination==null?buffer.Length:length-at,length-at));
    if(read==0)return false;
    at+=read;
   }
   return true;
  }
  void Handle(Stream s){
   var deadline=Stopwatch.StartNew();var bytes=new List<byte>();while(bytes.Count<8192){if(deadline.ElapsedMilliseconds>2500)return;s.ReadTimeout=(int)Math.Max(1,2500-deadline.ElapsedMilliseconds);int b=s.ReadByte();if(b<0)return;bytes.Add((byte)b);int n=bytes.Count;if(n>=4&&bytes[n-4]==13&&bytes[n-3]==10&&bytes[n-2]==13&&bytes[n-1]==10)break;}
   if(bytes.Count>=8192){J(s,400,new{error="headers"});return;}
   string[] lines=Encoding.ASCII.GetString(bytes.ToArray()).Split(new[]{"\r\n"},StringSplitOptions.None);string[] first=lines[0].Split(' ');if(first.Length!=3){J(s,400,new{error="request"});return;}
   var headers=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);foreach(string l in lines.Skip(1)){if(l=="")break;int x=l.IndexOf(':');if(x<=0||headers.ContainsKey(l.Substring(0,x))){J(s,400,new{error="header"});return;}headers[l.Substring(0,x)]=l.Substring(x+1).Trim();}
   string host;if(!headers.TryGetValue("Host",out host)||host!="127.0.0.1:"+Port||headers.ContainsKey("Transfer-Encoding")){J(s,403,new{error="host"});return;}
   string method=first[0],path=first[1];
   if(method=="GET"&&path=="/"){Reply(s,200,"text/html; charset=utf-8",File.ReadAllBytes(Path.Combine(BaseDir,"interface.html")));return;}
   string auth;if(!headers.TryGetValue("X-Desktop-Token",out auth)||auth!=token){
    // A client using Expect may still be waiting for a response before sending its body.
    // In that case reject immediately; otherwise discard only a correctly framed, bounded POST.
    int rejectedLength;string expect;
    if(method=="POST"&&BodyLength(headers,out rejectedLength)&&
       !(headers.TryGetValue("Expect",out expect)&&String.Equals(expect,"100-continue",StringComparison.OrdinalIgnoreCase))){
     if(!ReadFixedBody(s,deadline,rejectedLength,null))return;
    }
    J(s,403,new{error="token"});return;
   }
   if(method=="GET"&&path=="/api/config"){lock(gate){J(s,200,new{config=config,revision=revision});}return;}
   if(method=="GET"&&path=="/api/desktop"){DesktopStatus(s);return;}
   if(method=="GET"&&path=="/api/diagnostics"){J(s,200,new{checks=DiagnosticChecks()});return;}
   if(method=="GET"&&path=="/api/status"){var snap=snapshot;if(snap==null||Math.Abs((DateTime.UtcNow-new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalMilliseconds-snap.time)>6000){J(s,503,new{error="warming_up"});return;}J(s,200,snap);return;}
   if(method=="POST"&&(path=="/api/config"||path=="/api/action"||path=="/api/desktop"||path=="/api/native")){
    int len;if(!BodyLength(headers,out len)||len<1){J(s,400,new{error="length"});return;}
    byte[] body=new byte[len];if(!ReadFixedBody(s,deadline,len,body))return;
    string json=Encoding.UTF8.GetString(body);
    try{if(path=="/api/desktop"){var req=Json().Deserialize<DesktopWrite>(json);if(req==null||!Connected(req.device)){J(s,400,new{error="device"});return;}long current;int code=preferences.Save(req.device,req.prefs,req.expectedRevision,out current);J(s,code,new{ok=code==200,revision=current});return;}
    if(path=="/api/native"){var req=Json().Deserialize<NativeAction>(json);bool success=RunNative(req);J(s,success?200:400,new{ok=success});return;}
    if(path=="/api/config"){var request=Json().Deserialize<ConfigWrite>(json);lock(gate){if(request==null||request.expectedRevision!=revision){J(s,409,new{ok=false,revision=revision,error="conflict"});return;}bool ok=SaveConfig(request.config);J(s,ok?200:400,new{ok=ok,revision=revision});}}
    else{var a=Json().Deserialize<Dictionary<string,string>>(json);string id;bool ok=false;if(a!=null&&a.TryGetValue("id",out id)){string rawSlot,scene,rawRevision; if(a.TryGetValue("slot",out rawSlot)){int slot;long expectedRevision;lock(gate){var snap=snapshot;if(snap!=null&&a.TryGetValue("scene",out scene)&&a.TryGetValue("revision",out rawRevision)&&Int64.TryParse(rawRevision,out expectedRevision)&&expectedRevision==revision&&snap.revision==revision&&snap.scene==scene&&(DateTime.UtcNow-new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalMilliseconds-snap.time<=5000&&Int32.TryParse(rawSlot,out slot)&&slot>=0&&slot<snap.keys.Length&&snap.keys[slot].enabled&&snap.keys[slot].id==id)ok=RunKey(id,snap.displays.Length>snap.source?snap.displays[snap.source].name:null);}}else ok=RunKey(id);}J(s,ok?200:400,new{ok=ok});}}catch{J(s,400,new{error="invalid"});}return;
   }
   J(s,404,new{error="not_found"});
  }
  [STAThread] static void Main(string[] args){if(args.Length>0&&args[0]=="--taskbar-guard"){Environment.ExitCode=TaskbarGuard.RunChild(args);return;}using(var mutex=new Mutex(false,"Local\\DesktopScenesBridge")){bool acquired;try{acquired=mutex.WaitOne(0);}catch(AbandonedMutexException){acquired=true;}if(!acquired){MessageBox.Show("Панель уже запущена. Откройте её из системного трея.");return;}try{try{Native.SetProcessDpiAwarenessContext(new IntPtr(-4));}catch{Native.SetProcessDPIAware();}Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);using(var host=new Host(args.Any(a=>String.Equals(a,"--diagnostics",StringComparison.OrdinalIgnoreCase))))Application.Run(host);}catch(Exception e){MessageBox.Show("Не удалось запустить: "+e.Message,"Windows · desktop scenes");}finally{mutex.ReleaseMutex();}}}
 }
}
