using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Globalization;

namespace DesktopScenesDiagnostics {
 public sealed class Result {
  public string name {get;set;}
  public string status {get;set;}
  public string evidence {get;set;}
  public string recommendation {get;set;}
  public long durationMs {get;set;}
 }
 sealed class Skipped : Exception { public Skipped(string message):base(message){} }
 sealed class Tester {
  const int Port=48172;
  static readonly string BaseDir=AppDomain.CurrentDomain.BaseDirectory;
  static readonly string DataDir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DesktopScenes");
  static readonly string SessionPath=Path.Combine(DataDir,"session.json");
  static readonly JavaScriptSerializer Json=new JavaScriptSerializer{MaxJsonLength=4194304,RecursionLimit=64};
  static readonly UTF8Encoding Utf8=new UTF8Encoding(false);
  readonly List<Result> results=new List<Result>();
  bool sandbox,hostReady;
  string token,hostExe,output;
  int deadline=30000;
  Process host,dummy;
  long configuredDesktopRevision;
  string selectedDevice,selectedMode,selectedAccent;
  bool selectedDock,selectedSnow,selectedWidgets;
  readonly Stopwatch entire=Stopwatch.StartNew();
  DateTime started=DateTime.UtcNow;
  HashSet<string> baseIds=new HashSet<string>(StringComparer.Ordinal);
  [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
  [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
  delegate bool EnumWindowCallback(IntPtr hwnd,IntPtr data);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowCallback callback,IntPtr data);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent,EnumWindowCallback callback,IntPtr data);
  [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr hwnd);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd,StringBuilder text,int capacity);
  [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd,out CaptureRect rect);
  [StructLayout(LayoutKind.Sequential)] struct CapturePoint{public int X,Y;}
  [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hwnd,ref CapturePoint point);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd,StringBuilder text,int capacity);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
  [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
  [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] static extern bool PrintWindow(IntPtr hwnd,IntPtr hdc,uint flags);
  [StructLayout(LayoutKind.Sequential)] struct CaptureRect {public int L,T,R,B;}
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd,out CaptureRect rect);
  [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd,uint message,IntPtr wparam,IntPtr lparam);
  class Response { public int Code; public string Text; public Dictionary<string,object> Obj(){return Json.Deserialize<Dictionary<string,object>>(Text);} }
  static void Assert(bool b,string reason){if(!b)throw new InvalidOperationException(reason);}
  static Dictionary<string,object> Obj(object value){var d=value as Dictionary<string,object>;Assert(d!=null,"Ожидался объект JSON");return d;}
  static object[] Arr(object value){Assert(value!=null&&!(value is string)&&value is IEnumerable,"Ожидался массив JSON");return ((IEnumerable)value).Cast<object>().ToArray();}
  static object Val(Dictionary<string,object> d,string name){object v;return d.TryGetValue(name,out v)?v:null;}
  static string Str(object value){return Convert.ToString(value,CultureInfo.InvariantCulture);}
  static long Num(object value){Assert(value!=null,"Отсутствует числовое значение");return Convert.ToInt64(value,CultureInfo.InvariantCulture);}
  static bool Bool(object value){Assert(value is bool,"Отсутствует логическое значение");return (bool)value;}
  static string Safe(string value,string secret){
   string s=(value??"").Replace("\r"," ").Replace("\n"," ");
   if(!String.IsNullOrEmpty(secret))s=s.Replace(secret,"[скрыто]");
   return s.Length>900?s.Substring(0,900)+"…":s;
  }
  void Add(string name,string status,string evidence,string recommendation,long ms=0){
   var r=new Result{name=Safe(name,token),status=status,evidence=Safe(evidence,token),recommendation=Safe(recommendation,token),durationMs=ms};
   results.Add(r);Console.WriteLine("{0}  {1} — {2}",r.status,r.name,r.evidence);
  }
  void Check(string name,Func<string> test,string advice){
   var watch=Stopwatch.StartNew();try{string evidence=test();Add(name,"PASS",String.IsNullOrEmpty(evidence)?"Проверка выполнена":evidence,"",watch.ElapsedMilliseconds);}
   catch(Skipped ex){Add(name,"SKIP",ex.Message,advice,watch.ElapsedMilliseconds);}
   catch(Exception ex){Add(name,"FAIL",ex.GetType().Name+": "+ex.Message,advice,watch.ElapsedMilliseconds);}
  }
  void Skip(string name,string evidence,string advice){Add(name,"SKIP",evidence,advice);}
  static bool HasPort(){return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x=>x.Port==Port);}
  static string ReadLimited(Stream stream,int max){using(var ms=new MemoryStream()){var buf=new byte[8192];int n;while((n=stream.Read(buf,0,buf.Length))>0){if(ms.Length+n>max)throw new InvalidDataException("Ответ превысил допустимый размер");ms.Write(buf,0,n);}return Encoding.UTF8.GetString(ms.ToArray());}}
  Response Req(string path,string method="GET",object body=null,string auth=null){
   Assert(path.StartsWith("/")&&!path.StartsWith("//"),"Недопустимый маршрут");
   if(!sandbox)Assert(method=="GET","В режиме чтения запрещены запросы изменения");
   var r=(HttpWebRequest)WebRequest.Create("http://127.0.0.1:"+Port+path);
   r.Method=method;r.Proxy=null;r.AllowAutoRedirect=false;r.KeepAlive=false;r.Timeout=5000;r.ReadWriteTimeout=5000;r.ServicePoint.Expect100Continue=false;
   if(auth!=null)r.Headers["X-Desktop-Token"]=auth;
   if(body!=null){byte[] bytes=Encoding.UTF8.GetBytes(Json.Serialize(body));Assert(bytes.Length<=262144,"Тестовое тело запроса слишком велико");r.ContentType="application/json";r.ContentLength=bytes.Length;using(var s=r.GetRequestStream())s.Write(bytes,0,bytes.Length);}
   HttpWebResponse response;
   try{response=(HttpWebResponse)r.GetResponse();}catch(WebException ex){response=ex.Response as HttpWebResponse;if(response==null)throw;}
   using(response)using(var s=response.GetResponseStream()){Assert(s!=null,"Пустой поток HTTP");return new Response{Code=(int)response.StatusCode,Text=ReadLimited(s,4194304)};}
  }
  static bool FreshStatus(Dictionary<string,object> s){try{double now=(DateTime.UtcNow-new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)).TotalMilliseconds;return Math.Abs(now-Num(Val(s,"time")))<=6000;}catch{return false;}}
  Dictionary<string,object> Get(string route){var r=Req(route,auth:token);Assert(r.Code==200,route+" HTTP "+r.Code);var obj=r.Obj();if(route=="/api/status")Assert(FreshStatus(obj),"Устаревший снимок Windows");return obj;}
  Dictionary<string,object> WaitStatus(Func<Dictionary<string,object>,bool> test,int ms=0){
   var watch=Stopwatch.StartNew();if(ms<=0)ms=deadline;
   while(watch.ElapsedMilliseconds<ms){try{var r=Req("/api/status",auth:token);if(r.Code==200){var s=r.Obj();if(FreshStatus(s)&&test(s))return s;}}catch(WebException){}Thread.Sleep(300);}
   throw new TimeoutException("Ожидаемый снимок состояния не появился за "+ms+" мс");
  }
  static Process Launch(string path,string args){return Process.Start(new ProcessStartInfo(path,args){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(path)});}
  static void StopOwned(Process p){if(p==null)return;try{if(!p.HasExited){p.Kill();p.WaitForExit(5000);}}catch{}p.Dispose();}
  void Connect(Process owned,string old=null){
   var clock=Stopwatch.StartNew();
   while(clock.ElapsedMilliseconds<deadline){
    if(owned!=null&&owned.HasExited)throw new InvalidOperationException("Тестовый процесс завершился до готовности API");
    try {
     if(File.Exists(SessionPath)){var s=Json.Deserialize<Dictionary<string,object>>(File.ReadAllText(SessionPath));string t=Str(Val(s,"token"));
      if(System.Text.RegularExpressions.Regex.IsMatch(t,"^[0-9a-f]{64}$")&&t!=old&&Num(Val(s,"port"))==Port){
       token=t;var res=Req("/api/status",auth:token);if(res.Code==200&&FreshStatus(res.Obj())){hostReady=true;return;}
      }
     }
    }catch(Exception){}
    Thread.Sleep(400);
   }
   throw new TimeoutException("Не получен свежий локальный сеанс программы");
  }
  static void EnsureId(string id){Assert(!String.IsNullOrEmpty(id)&&id.Length<=64&&id.All(c=>c>='a'&&c<='z'||c>='0'&&c<='9'||c=='_'),"Некорректный ID");}
  HashSet<string> ValidateProfiles(Dictionary<string,object> cfg,bool baseline){
   object[] profiles=Arr(Val(cfg,"profiles"));Assert(profiles.Length>=52&&profiles.Length<=160,"Непредусмотренное число профилей: "+profiles.Length);
   if(baseline)Assert(profiles.Length==52,"Базовых профилей должно быть 52");
   var ids=new HashSet<string>(StringComparer.Ordinal);foreach(object item in profiles){var p=Obj(item);string id=Str(Val(p,"id"));EnsureId(id);Assert(ids.Add(id),"Повтор ID профиля");Assert(!String.IsNullOrWhiteSpace(Str(Val(p,"name"))),"Пустое имя профиля");Assert(Val(p,"isGame") is bool,"Нет флага игровой сцены");var keys=Arr(Val(p,"keys"));Assert(keys.Length==15,"В профиле "+id+" не 15 кнопок");foreach(var entry in keys){var k=Obj(entry);EnsureId(Str(Val(k,"id")));Assert(!String.IsNullOrWhiteSpace(Str(Val(k,"label"))),"Нет подписи");Assert(new[]{"action","metric"}.Contains(Str(Val(k,"type"))),"Некорректный тип кнопки");}}
   Assert(ids.Contains("desktop")&&ids.Contains("game")&&ids.Contains(Str(Val(cfg,"manual"))),"Обязательные профили отсутствуют");
   if(!baseline)Assert(baseIds.All(ids.Contains),"Утеряны встроенные профили");
   Assert(new[]{"auto","0","1"}.Contains(Str(Val(cfg,"source")))&&new[]{"auto","manual"}.Contains(Str(Val(cfg,"mode"))),"Некорректный режим");
   var bindings=Obj(Val(cfg,"bindings"));Assert(bindings.Keys.All(ids.Contains),"Привязка отсутствующего профиля");Assert(bindings.Values.Select(Str).Distinct(StringComparer.OrdinalIgnoreCase).Count()==bindings.Count,"Повтор привязок EXE");
   return ids;
  }
  static string Under(string dir,string relative){
   string root=Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)+Path.DirectorySeparatorChar;
   string full=Path.GetFullPath(Path.Combine(root,relative));Assert(full.StartsWith(root,StringComparison.OrdinalIgnoreCase),"Недопустимый путь ресурса");return full;
  }
  static void CheckIcon(string dir,string rel){Assert(!String.IsNullOrEmpty(rel),"В манифесте нет ресурса");string path=Under(dir,rel);if(Path.HasExtension(path))Assert(File.Exists(path),"Не найден ресурс "+rel);else Assert(File.Exists(path+".png")||File.Exists(path+".svg"),"Не найден ресурс "+rel);}
  void StaticChecks(){
   Check("Базовые сцены и 15 кнопок",()=>{baseIds=ValidateProfiles(Json.Deserialize<Dictionary<string,object>>(File.ReadAllText(Path.Combine(BaseDir,"default-config.json"))),true);return baseIds.Count+" встроенных профилей, "+(baseIds.Count*15)+" проверенных кнопок";},"Распакуйте весь комплект и восстановите default-config.json.");
   Check("Семь разделов интерфейса (структура)",()=>{string html=File.ReadAllText(Path.Combine(BaseDir,"interface.html"));string[] sections={"dual","main","second","panels","files","settings","deck"};Assert(html.Contains("function render")&&html.Contains("function go")&&html.Contains("deckContextProfiles"),"Не найдены основные функции HTML");foreach(string name in sections)Assert(html.Contains("['"+name+"',")||html.Contains("['"+name+"']"),"Не найден раздел "+name);return "Объявлены все 7 разделов, это статическая проверка, не визуальный запуск";},"Проверьте распаковку файла interface.html.");
   Check("Ресурсы и манифест Stream Deck",()=>{string dir=Path.Combine(BaseDir,"StreamDeck","local.desktop.scenes.sdPlugin");var m=Json.Deserialize<Dictionary<string,object>>(File.ReadAllText(Path.Combine(dir,"manifest.json")));var actions=Arr(Val(m,"Actions"));Assert(actions.Length==15,"Ожидалось 15 действий");var ids=new HashSet<string>(StringComparer.Ordinal);foreach(var a in actions){var x=Obj(a);string id=Str(Val(x,"UUID"));Assert(ids.Add(id),"Повтор UUID");CheckIcon(dir,Str(Val(x,"Icon")));foreach(var state in Arr(Val(x,"States")))CheckIcon(dir,Str(Val(Obj(state),"Image")));}for(int i=1;i<=15;i++)Assert(ids.Contains("local.desktop.scenes.slot"+i.ToString("00")),"Отсутствует слот "+i);Assert(File.Exists(Under(dir,Str(Val(m,"CodePath")))),"Нет кода плагина");CheckIcon(dir,Str(Val(m,"Icon")));CheckIcon(dir,Str(Val(m,"CategoryIcon")));return "15 действий и соответствующие файлы доступны";},"Восстановите папку StreamDeck из архива.");
   Check("Нативный исполняемый файл",()=>{Assert(File.Exists(hostExe),"DesktopScenes.exe не найден");return "Собранный файл присутствует; запуск проверяется отдельно";},"Выполните Start.cmd для компиляции.");
  }
  static double Percent(object v){string s=Str(v);double n;Assert(s.EndsWith("%")&&Double.TryParse(s.Substring(0,s.Length-1),NumberStyles.Float,CultureInfo.InvariantCulture,out n)&&n>=0&&n<=100,"Некорректный процент");return Double.Parse(s.Substring(0,s.Length-1),CultureInfo.InvariantCulture);}
  static void ValidPrefs(Dictionary<string,object> p){Assert(!String.IsNullOrWhiteSpace(Str(Val(p,"device"))),"Пустой ID дисплея");Assert(new[]{"desktop","game","design","work","media"}.Contains(Str(Val(p,"mode"))),"Недопустимый режим дисплея");Bool(Val(p,"dock"));Bool(Val(p,"snow"));Bool(Val(p,"widgets"));Assert(System.Text.RegularExpressions.Regex.IsMatch(Str(Val(p,"accent")),"^#[0-9a-fA-F]{6}$"),"Неверный акцент дисплея");}
  void LiveChecks(){
   Check("Локальный HTTP и защита токеном",()=>{var html=Req("/");Assert(html.Code==200&&html.Text.Contains("deckContextProfiles"),"HTML не получен");foreach(string route in new[]{"/api/status","/api/config","/api/desktop","/api/diagnostics"}){Assert(Req(route).Code==403,"Принят запрос без токена: "+route);Assert(Req(route,auth:new string('0',64)).Code==403,"Принят запрос с неверным токеном: "+route);}return "HTML получен; 8 неавторизованных GET отклонены";},"Не открывайте локальный порт в сеть; проверьте запуск новой версии.");
   Check("Актуальная библиотека профилей",()=>{var r=Get("/api/config");Assert(Num(Val(r,"revision"))>=1,"Некорректная ревизия");var ids=ValidateProfiles(Obj(Val(r,"config")),false);return ids.Count+" сохраненных профилей, в том числе все встроенные";},"Восстановите настройки из корректного файла.");
   Check("Нативная геометрия дисплеев",()=>{var s=WaitStatus(x=>true);var displays=Arr(Val(s,"displays"));Assert(displays.Length>0,"Дисплеи не найдены");var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);int primary=0;foreach(var d in displays){var obj=Obj(d);Assert(names.Add(Str(Val(obj,"name")))&&!String.IsNullOrWhiteSpace(Str(Val(obj,"name"))),"Пустой или повторный дисплей");Assert(Num(Val(obj,"width"))>0&&Num(Val(obj,"height"))>0,"Недопустимый размер");Num(Val(obj,"x"));Num(Val(obj,"y"));if(Bool(Val(obj,"primary")))primary++;}Assert(primary==1,"Не определен основной дисплей");Assert(Num(Val(s,"source"))>=0&&Num(Val(s,"source"))<displays.Length,"Некорректный активный индекс");Assert(Num(Val(s,"foreground"))>=0&&Num(Val(s,"foreground"))<displays.Length,"Некорректный индекс фокуса");Assert(Arr(Val(s,"keys")).Length==15,"Нет полного снимка клавиш");return "Windows сообщил "+displays.Length+" дисплеев; геометрия и выбор индекса корректны";},"Проверьте подключение дисплеев и параметры масштабирования.");
   Check("Реальные показания CPU и RAM",()=>{var s=WaitStatus(x=>Obj(Val(x,"metrics")).ContainsKey("cpu")&&Obj(Val(x,"metrics")).ContainsKey("ram"));var m=Obj(Val(s,"metrics"));Percent(Val(m,"cpu"));Percent(Val(m,"ram"));return "Оба показателя получены из Windows, в диапазоне 0–100%";},"Проверьте, что программа запущена достаточно долго для первого измерения.");
   Check("Телеметрия NVIDIA",()=>{var m=Obj(Val(Get("/api/status"),"metrics"));if(!m.ContainsKey("gpu"))throw new Skipped("GPU-телеметрия недоступна: драйвер NVIDIA, устройство или nvidia-smi отсутствует");Percent(Val(m,"gpu"));if(m.ContainsKey("vram"))Percent(Val(m,"vram"));return "Загрузка GPU получена"+(m.ContainsKey("vram")?", использование VRAM получено":"; VRAM недоступна");},"Установите официальный драйвер NVIDIA либо проверяйте на ПК с поддерживаемым GPU.");
   Check("Реальная телеметрия FPS и времени кадра",()=>{var m=Obj(Val(Get("/api/status"),"metrics"));if(!m.ContainsKey("fps"))throw new Skipped("Нет свежих кадров выбранного процесса из настроенного CSV PresentMon");double fps,frame;string rawFrame=Str(Val(m,"frame"));Assert(Double.TryParse(Str(Val(m,"fps")),NumberStyles.Float,CultureInfo.InvariantCulture,out fps)&&fps>0&&!Double.IsInfinity(fps),"Некорректный FPS");Assert(rawFrame.EndsWith(" мс")&&Double.TryParse(rawFrame.Substring(0,rawFrame.Length-3),NumberStyles.Float,CultureInfo.InvariantCulture,out frame)&&frame>0&&!Double.IsInfinity(frame),"Некорректное время кадра");return "Получены реальные значения PresentMon (связь с частотой дисплея не предполагается)";},"Настройте CSV PresentMon и запустите игру; датчик не эмулируется.");
   Check("Настройки рабочих столов и независимые ID",()=>{var r=Get("/api/desktop");Assert(Num(Val(r,"revision"))>=1,"Нет корректной ревизии рабочего стола");var prefs=Arr(Val(r,"monitors"));Assert(prefs.Length>0,"Нет настроек дисплеев");var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);foreach(var p in prefs){var d=Obj(p);ValidPrefs(d);Assert(names.Add(Str(Val(d,"device"))),"Повтор настроек дисплея");}Obj(Val(r,"system"));Obj(Val(r,"capabilities"));return prefs.Length+" независимых записей; схема, акцент и режимы корректны";},"Перезапустите модуль и проверьте конфигурацию дисплеев.");
   Check("Аудиовыход и текущая громкость",()=>{var sys=Obj(Val(Get("/api/desktop"),"system"));var vol=Val(sys,"volume");if(vol==null)throw new Skipped("Громкость аудиовыхода Windows недоступна");long v=Num(vol);Assert(v>=0&&v<=100,"Громкость вне диапазона");return "Громкость получена через Windows, устройство не изменялось";},"Проверьте активное устройство воспроизведения.");
   Check("Аудиовыход: состояние отключения звука",()=>{var sys=Obj(Val(Get("/api/desktop"),"system"));var mute=Val(sys,"outputMuted");if(mute==null)throw new Skipped("Состояние отключения аудиовыхода недоступно");Bool(mute);return "Состояние чтения доступно; звук не переключался";},"Проверьте устройство воспроизведения.");
   Check("Микрофон: состояние отключения",()=>{var sys=Obj(Val(Get("/api/desktop"),"system"));var mute=Val(sys,"micMuted");if(mute==null)throw new Skipped("Нет доступного устройства записи или API не вернул состояние");Bool(mute);return "Состояние чтения доступно; микрофон не переключался";},"Подключите и разрешите устройство записи.");
   Check("Сеть: состояние интерфейса",()=>{var sys=Obj(Val(Get("/api/desktop"),"system"));string net=Str(Val(sys,"network"));if(String.IsNullOrWhiteSpace(net)||net=="Недоступно")throw new Skipped("Состояние интерфейса недоступно");return "Состояние Windows получено (внешняя сеть не проверялась)";},"Проверьте подключение в настройках Windows. Внешние сервисы не вызываются.");
   Check("Периферийные аккумуляторы",()=>{var sys=Obj(Val(Get("/api/desktop"),"system"));var batteries=Arr(Val(sys,"batteries"));int real=0,peripheral=0;foreach(var b in batteries){var x=Obj(b);var pc=Val(x,"percent");if(pc==null)continue;long n=Num(pc);Assert(n>=0&&n<=100,"Неверный заряд аккумулятора");Assert(!String.IsNullOrWhiteSpace(Str(Val(x,"name")))&&!String.IsNullOrWhiteSpace(Str(Val(x,"source"))),"Не указан источник аккумулятора");real++;if(Str(Val(x,"source"))=="Windows Device Property")peripheral++;}if(real==0)throw new Skipped("Windows не сообщил надежных значений заряда");if(peripheral==0)throw new Skipped("Заряд системной батареи получен; периферийная телеметрия отсутствует");return "Надежные значения: "+real+"; источники указаны. Не все модели периферии гарантированно поддерживаются";},"Проверьте поддержку батареи устройством и драйвером; отсутствующие данные не подменяются.");
   Check("Поддержка API обоев",()=>{var sys=Obj(Val(Get("/api/desktop"),"system"));if(!Bool(Val(sys,"wallpaperAvailable")))throw new Skipped("API раздельных обоев Windows недоступен");return "Интерфейс Windows доступен; изображение не изменялось";},"Проверьте разрешения персонализации Windows.");
   Check("Конфигурация HAPP",()=>{var r=Get("/api/desktop");if(!Bool(Val(r,"happConfigured")))throw new Skipped("Не указан доступный HAPP.exe");return "Настроенный исполняемый файл существует. VPN-сессия не проверялась";},"Укажите путь к HAPP.exe в трее; проверьте подключение вручную.");
   Check("Нативные самопроверки",()=>{var r=Get("/api/diagnostics");var checks=Arr(Val(r,"checks"));Assert(checks.Length>0,"Список нативных проверок пуст");foreach(var row in checks){var x=Obj(row);string status=Str(Val(x,"status")).ToUpperInvariant();Assert(new[]{"PASS","FAIL","SKIP"}.Contains(status),"Неизвестный статус проверки");Assert(!String.IsNullOrWhiteSpace(Str(Val(x,"name"))),"Нет имени нативной проверки");Add("Нативный модуль · "+Str(Val(x,"name")),status,Str(Val(x,"message")),status=="PASS"?"":"Сверьте ограничение либо сообщение модуля.");}return "Получено "+checks.Length+" отдельных результатов; статусы сохранены без повышения SKIP до PASS";},"Проверьте, что запущена новая сборка.");
  }
  // Main-PC checks: query Windows and the localhost bridge without changing user state.
  [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct PcDisplayDevice {
   public uint cb;
   [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string name;
   [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string description;
   public uint flags;
   [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string id;
   [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string key;
  }
  // DEVMODEW, display arm of the documented printer/display union (16 bytes).
  [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct PcDisplayMode {
   [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string name;
   public ushort specVersion,driverVersion,size,driverExtra;
   public uint fields;
   public int positionX,positionY;
   public uint orientation,fixedOutput;
   public short color,duplex,yResolution,ttOption,collate;
   [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string formName;
   public ushort logPixels;
   public uint bitsPerPel,width,height,displayFlags,frequency,icmMethod,icmIntent,mediaType,ditherType,reserved1,reserved2,panningWidth,panningHeight;
  }
  [DllImport("user32.dll",EntryPoint="EnumDisplayDevicesW",CharSet=CharSet.Unicode)]
  [return:MarshalAs(UnmanagedType.Bool)] static extern bool PcEnumDisplayDevices(string name,uint index,ref PcDisplayDevice device,uint flags);
  [DllImport("user32.dll",EntryPoint="EnumDisplaySettingsW",CharSet=CharSet.Unicode)]
  [return:MarshalAs(UnmanagedType.Bool)] static extern bool PcEnumDisplaySettings(string name,uint index,ref PcDisplayMode mode);
  static PcDisplayDevice PcNewDevice(){return new PcDisplayDevice{cb=(uint)Marshal.SizeOf(typeof(PcDisplayDevice))};}
  static Screen[] PcScreens(){return Screen.AllScreens.OrderByDescending(x=>x.Primary).ThenBy(x=>x.Bounds.X).ThenBy(x=>x.Bounds.Y).ThenBy(x=>x.DeviceName,StringComparer.OrdinalIgnoreCase).ToArray();}
  static string PcLayout(Screen[] screens){return String.Join("; ",screens.Select((x,i)=>"Дисплей "+(i+1)+": "+x.Bounds.Width+"×"+x.Bounds.Height+" @ "+x.Bounds.X+","+x.Bounds.Y+(x.Primary?" (основной)":"")).ToArray());}
  static bool PcContains(string value,string phrase){return value!=null&&value.IndexOf(phrase,StringComparison.OrdinalIgnoreCase)>=0;}
  // Only test presence of the named processes in the current Windows session.
  static bool PcProcessRunning(string name){
   Process[] processes=null;
   try{using(var self=Process.GetCurrentProcess()){int session=self.SessionId;processes=Process.GetProcessesByName(name);return processes.Any(p=>{try{return !p.HasExited&&p.SessionId==session;}catch{return false;}});}}
   catch{return false;}
   finally{if(processes!=null)foreach(var p in processes)p.Dispose();}
  }
  [StructLayout(LayoutKind.Sequential)] struct PcDeviceInfo {public uint cbSize;public Guid classGuid;public uint devInst;public IntPtr reserved;}
  [DllImport("setupapi.dll",EntryPoint="SetupDiGetClassDevsW",CharSet=CharSet.Unicode,SetLastError=true)] static extern IntPtr PcGetDevices(IntPtr cls,IntPtr enumerator,IntPtr parent,uint flags);
  [DllImport("setupapi.dll",EntryPoint="SetupDiEnumDeviceInfo",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool PcEnumDeviceInfo(IntPtr set,uint index,ref PcDeviceInfo info);
  [DllImport("setupapi.dll",EntryPoint="SetupDiGetDeviceRegistryPropertyW",CharSet=CharSet.Unicode,SetLastError=true)]
  [return:MarshalAs(UnmanagedType.Bool)] static extern bool PcGetDeviceProperty(IntPtr set,ref PcDeviceInfo info,uint property,out uint type,[Out] byte[] value,uint bytes,out uint needed);
  [DllImport("setupapi.dll",EntryPoint="SetupDiDestroyDeviceInfoList",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool PcDestroyDevices(IntPtr set);
  static bool PcNamedStreamDeckPresent(){
   IntPtr set=new IntPtr(-1);
   try{
    set=PcGetDevices(IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,6); // DIGCF_PRESENT | DIGCF_ALLCLASSES
    if(set==IntPtr.Zero||set==new IntPtr(-1))return false;
    var sw=Stopwatch.StartNew();var buf=new byte[2048];
    for(uint i=0;i<2048&&sw.ElapsedMilliseconds<2000;i++){
     var info=new PcDeviceInfo{cbSize=(uint)Marshal.SizeOf(typeof(PcDeviceInfo))};if(!PcEnumDeviceInfo(set,i,ref info))break;
     // SPDRP_DEVICEDESC / SPDRP_FRIENDLYNAME. Do not query serial numbers or instance IDs.
     foreach(uint prop in new uint[]{0,12}){
      uint kind,length;if(PcGetDeviceProperty(set,ref info,prop,out kind,buf,(uint)buf.Length,out length)&&kind==1&&length>=2&&length<=buf.Length&&length%2==0){
       if(PcContains(Encoding.Unicode.GetString(buf,0,(int)length).TrimEnd('\0'),"Stream Deck"))return true;
      }
     }
    }
   }catch{}
   finally{if(set!=IntPtr.Zero&&set!=new IntPtr(-1))try{PcDestroyDevices(set);}catch{}}
   return false;
  }
  static bool PcSameFile(string a,string b){
   try{var x=new FileInfo(a);var y=new FileInfo(b);return x.Exists&&y.Exists&&x.Length==y.Length&&x.Length>0&&x.Length<=1048576&&File.ReadAllBytes(a).SequenceEqual(File.ReadAllBytes(b));}catch{return false;}
  }
  void PcHardwareChecks(){
   if(sandbox)return;
   Check("ПК · два независимых дисплея",()=>{
    var screens=PcScreens();if(screens.Length<2)throw new Skipped("Windows сообщает только "+screens.Length+" логических дисплеев; проверка расширенного рабочего стола не выполнена");
    for(int i=0;i<screens.Length;i++)for(int j=i+1;j<screens.Length;j++)if(Rectangle.Intersect(screens[i].Bounds,screens[j].Bounds).Width>0&&Rectangle.Intersect(screens[i].Bounds,screens[j].Bounds).Height>0)throw new Skipped("Границы дисплеев пересекаются; независимый расширенный рабочий стол не подтверждён");
    Assert(screens.Count(x=>x.Primary)==1,"Некорректный основной дисплей Windows");return PcLayout(screens);
   },"Подключите оба монитора и выберите расширение рабочего стола в параметрах Windows.");
   Check("ПК · текущие режимы частоты дисплеев",()=>{
    Assert(Marshal.SizeOf(typeof(PcDisplayMode))==220,"Неверный размер DEVMODEW");var screens=PcScreens();if(screens.Length==0)throw new Skipped("Нет активных дисплеев");var facts=new List<string>();bool complete=true;
    for(int i=0;i<screens.Length;i++){
     var mode=new PcDisplayMode{size=(ushort)Marshal.SizeOf(typeof(PcDisplayMode))};
     bool ok=PcEnumDisplaySettings(screens[i].DeviceName,0xffffffff,ref mode)&&(mode.fields&0x00400000)!=0&&mode.frequency>1;
     if(!ok)complete=false;
     facts.Add("Дисплей "+(i+1)+": "+(ok?mode.frequency+" Гц":"неизвестно"));
    }
    string evidence=String.Join("; ",facts.ToArray())+" (режим Windows, не измерение FPS)";if(!complete)throw new Skipped(evidence);return evidence;
   },"Проверьте текущую частоту каждого дисплея в дополнительных параметрах экрана.");
   Check("ПК · модели TITAN ARMY C30SK PRO / Xiaomi X27G",()=>{
    Assert(Marshal.SizeOf(typeof(PcDisplayDevice))==840,"Неверный размер DISPLAY_DEVICEW");var screens=PcScreens();bool titan=false,xiaomi=false;
    foreach(var screen in screens)for(uint i=0;i<64;i++){
     var monitor=PcNewDevice();if(!PcEnumDisplayDevices(screen.DeviceName,i,ref monitor,0))break;
     if((monitor.flags&1)==0)continue; // only active monitor entries
     titan|=PcContains(monitor.description,"C30SK");xiaomi|=PcContains(monitor.description,"X27G");
    }
    string evidence="TITAN ARMY C30SK: "+(titan?"обнаружен":"не подтверждён")+"; Xiaomi X27G: "+(xiaomi?"обнаружен":"не подтверждён");
    if(!titan||!xiaomi)throw new Skipped(evidence+". Драйвер может сообщать универсальное имя монитора.");return evidence+". Тип кабеля и суффикс модели не проверяются";
   },"Если драйвер показывает Generic PnP Monitor, проверьте модель и подключение DP/HDMI в Windows вручную.");
   Check("ПК · NVIDIA RTX 4070 SUPER",()=>{
    bool found=false;for(uint i=0;i<64;i++){var adapter=PcNewDevice();if(!PcEnumDisplayDevices(null,i,ref adapter,0))break;if((adapter.flags&1)!=0&&PcContains(adapter.description,"RTX 4070 SUPER"))found=true;}
    if(!found)throw new Skipped("Драйвер активного дисплейного адаптера не подтвердил название RTX 4070 SUPER");return "Название RTX 4070 SUPER получено от текущего дисплейного адаптера Windows; нагрузка проверяется отдельно";
   },"Проверьте драйвер NVIDIA и подключение мониторов к видеокарте.");
   Check("ПК · HAPP запущен",()=>{if(!PcProcessRunning("happ"))throw new Skipped("Процесс happ.exe не обнаружен в текущем сеансе");return "Наблюдается работающий процесс happ.exe. Это не доказательство активного VPN или маршрутизации";},"Запустите HAPP вручную, если хотите проверить наличие приложения; трафик не проверяется.");
   Check("ПК · Stream Deck запущен",()=>{if(!PcProcessRunning("StreamDeck"))throw new Skipped("Процесс StreamDeck.exe не обнаружен в текущем сеансе");return "Работающий процесс StreamDeck.exe обнаружен; состояние клавиш неизвестно";},"Запустите штатное приложение Stream Deck.");
   Check("ПК · установленный плагин Stream Deck",()=>{
    string packaged=Path.Combine(BaseDir,"StreamDeck","local.desktop.scenes.sdPlugin");string installed=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Elgato","StreamDeck","Plugins","local.desktop.scenes.sdPlugin");
    if(!Directory.Exists(installed))throw new Skipped("Не найден установленный плагин DesktopScenes");
    if(!new[]{"manifest.json","plugin.js"}.All(file=>PcSameFile(Path.Combine(packaged,file),Path.Combine(installed,file))))throw new Skipped("Установленный манифест или код отличается от поставляемой версии либо недоступен");
    return "Установленный манифест и код совпадают с текущим комплектом; запуск плагина и нажатия не проверялись";
   },"При необходимости обновите плагин через Install_StreamDeck.cmd после закрытия Stream Deck.");
   Check("ПК · устройство Stream Deck в Windows",()=>{if(!PcNamedStreamDeckPresent())throw new Skipped("Windows не сообщил имя Stream Deck среди текущих PnP-устройств (возможен универсальный HID-драйвер)");return "Найдено присутствующее PnP-устройство с именем Stream Deck; USB-соединение и физические клавиши не испытывались";},"Подключите устройство, проверьте его имя и клавиши в штатном приложении.");
  }
  static string PcMetricRange(IEnumerable<Dictionary<string,object>> metrics,string key){
   var values=metrics.Where(x=>x.ContainsKey(key)).Select(x=>Percent(Val(x,key))).ToArray();if(values.Length==0)return key+": недоступно";
   return key+": "+values.Min().ToString("0.0",CultureInfo.InvariantCulture)+"–"+values.Max().ToString("0.0",CultureInfo.InvariantCulture)+"% ("+values.Length+" показаний API)";
  }
  void PcBridgeChecks(){
   if(sandbox)return;
   Check("ПК · совпадение геометрии и независимых настроек",()=>{
    var before=PcScreens();var status=Get("/api/status");var desktop=Get("/api/desktop");var after=PcScreens();
    if(before.Length<2)throw new Skipped("Нужно минимум два активных дисплея");
    if(!before.Select(s=>s.DeviceName+"|"+s.Bounds+"|"+s.Primary).SequenceEqual(after.Select(s=>s.DeviceName+"|"+s.Bounds+"|"+s.Primary)))throw new Skipped("Конфигурация экранов изменилась во время проверки");
    var actual=Arr(Val(status,"displays")).Select(Obj).ToArray();var settings=Arr(Val(desktop,"monitors")).Select(Obj).ToArray();
    Assert(actual.Length==before.Length&&settings.Length==before.Length,"Мост и Windows сообщили разное количество дисплеев");
    foreach(var screen in before){var d=actual.SingleOrDefault(x=>String.Equals(Str(Val(x,"name")),screen.DeviceName,StringComparison.OrdinalIgnoreCase));Assert(d!=null,"Мост не нашёл активный дисплей");
     Assert(Num(Val(d,"x"))==screen.Bounds.X&&Num(Val(d,"y"))==screen.Bounds.Y&&Num(Val(d,"width"))==screen.Bounds.Width&&Num(Val(d,"height"))==screen.Bounds.Height&&Bool(Val(d,"primary"))==screen.Primary,"Геометрия моста не соответствует Windows");
     var p=settings.SingleOrDefault(x=>String.Equals(Str(Val(x,"device")),screen.DeviceName,StringComparison.OrdinalIgnoreCase));Assert(p!=null,"Не найдено независимое состояние дисплея");ValidPrefs(p);
    }return before.Length+" активных дисплеев: точное совпадение границ, основной экран, по одной записи настроек";
   },"Не меняйте подключение или масштабирование во время проверки. При повторном несовпадении пришлите отчёт.");
   var samples=new List<Dictionary<string,object>>();var times=new List<long>();var latencies=new List<long>();var watch=Stopwatch.StartNew();
   Console.WriteLine("Наблюдение ПК: примерно 8 с. Можно переключать окна между дисплеями; тест сам ничего не запускает.");
   Check("ПК · обновление локальных снимков, около 8 секунд",()=>{
    while(watch.ElapsedMilliseconds<8000){var call=Stopwatch.StartNew();var status=Get("/api/status");call.Stop();samples.Add(status);times.Add(Num(Val(status,"time")));latencies.Add(call.ElapsedMilliseconds);int sleep=(int)Math.Min(1000,Math.Max(0,8000-watch.ElapsedMilliseconds));if(sleep>0)Thread.Sleep(sleep);}
    Assert(times.Count>=2&&times.Distinct().Count()>=2,"Мост не обновлял снимки за время наблюдения");
    Assert(times.Zip(times.Skip(1),(a,b)=>a<=b).All(x=>x),"Время снимков шло назад");
    return times.Count+" запросов; "+times.Distinct().Count()+" различных свежих снимков; ответы localhost: "+latencies.Min()+"–"+latencies.Max()+" мс (не задержка отрисовки)";
   },"Проверьте host.log, загрузку ПК и отсутствие зависаний моста.");
   Check("ПК · диапазоны реальной телеметрии",()=>{
    if(samples.Count<2)throw new Skipped("Недостаточно свежих снимков");var metrics=samples.Select(x=>Obj(Val(x,"metrics"))).ToArray();
    if(!metrics.Any(x=>x.ContainsKey("cpu")&&x.ContainsKey("ram")))throw new Skipped("Нет совместного снимка CPU/RAM");
    return String.Join("; ",new[]{"cpu","ram","gpu","vram"}.Select(k=>PcMetricRange(metrics,k)).ToArray())+". Это наблюдение, не нагрузочный тест и не измерение кадров";
   },"Запустите модуль и проверьте работу датчиков. Недоступные данные не имитируются.");
   Check("ПК · наблюдение смены автоматической сцены",()=>{
    if(samples.Count<2)throw new Skipped("Недостаточно наблюдений");if(samples.Any(x=>Str(Val(x,"mode"))!="auto"))throw new Skipped("Автоматический режим не был непрерывно включён");
    var sceneChanges=samples.Zip(samples.Skip(1),(a,b)=>Str(Val(a,"scene"))!=Str(Val(b,"scene"))).Count(x=>x);var focusChanges=samples.Zip(samples.Skip(1),(a,b)=>Num(Val(a,"foreground"))!=Num(Val(b,"foreground"))).Count(x=>x);
    if(sceneChanges==0)throw new Skipped("Смены сцены не наблюдалось; смен фокуса дисплея: "+focusChanges);
    return "Смен сцены: "+sceneChanges+"; смен фокуса дисплея: "+focusChanges+". Не доказывает правильность каждой игровой привязки";
   },"Включите автоматические сцены и переключайте фокус между известными приложениями/игрой во время 8-секундного наблюдения.");
   Check("ПК · снег по каждому включённому дисплею",()=>{
    var desktop=Get("/api/desktop");var prefs=Arr(Val(desktop,"monitors")).Select(Obj).Where(x=>Bool(Val(x,"snow"))).ToArray();if(prefs.Length==0)throw new Skipped("Снег выключен на всех дисплеях");
    var caps=Obj(Val(desktop,"capabilities"));var raw=Val(caps,"snowDisplays");if(raw==null)throw new Skipped("Нет диагностических состояний снежных слоёв");var rows=Arr(raw).Select(Obj).ToArray();int measured=0,errors=0,paused=0;
    foreach(var p in prefs){var row=rows.SingleOrDefault(x=>String.Equals(Str(Val(x,"device")),Str(Val(p,"device")),StringComparison.OrdinalIgnoreCase));if(row==null)continue;string phase=Str(Val(row,"phase"));if(phase=="error")errors++;if(phase=="paused")paused++;if(phase=="rendering"&&Bool(Val(row,"measured")))measured++;}
    string evidence="Включено: "+prefs.Length+"; свежие передачи: "+measured+"; на паузе: "+paused+"; ошибки: "+errors;
    Assert(errors==0,evidence);if(measured!=prefs.Length)throw new Skipped(evidence+". Не все включённые слои передавали кадры, возможна пауза в игре");return evidence+". Передачи API не равны FPS монитора";
   },"Включите снег вручную на обоих дисплеях, выйдите из полноэкранных окон и повторите тест.");
  }
  Dictionary<string,object> ConfigResponse(){return Get("/api/config");}
  long SaveConfig(Dictionary<string,object> cfg,long rev){var r=Req("/api/config","POST",new{expectedRevision=rev,config=cfg},token);Assert(r.Code==200,"POST config HTTP "+r.Code);return Num(Val(r.Obj(),"revision"));}
  long WriteDesktop(string device,Dictionary<string,object> prefs,long rev,int code){var r=Req("/api/desktop","POST",new{expectedRevision=rev,device=device,prefs=prefs},token);Assert(r.Code==code,"POST desktop HTTP "+r.Code+", ожидалось "+code);return code==200?Num(Val(r.Obj(),"revision")):rev;}
  static Dictionary<string,object> PrefByDevice(Dictionary<string,object> r,string name){return Arr(Val(r,"monitors")).Select(Obj).First(p=>String.Equals(Str(Val(p,"device")),name,StringComparison.OrdinalIgnoreCase));}
  static bool UserContentEqual(Dictionary<string,object> a,Dictionary<string,object> b){return new[]{"device","mode","dock","snow","widgets","accent","wallpaper"}.All(k=>Str(Val(a,k))==Str(Val(b,k)));}
  static bool FocusDummy(Process p){try{p.WaitForInputIdle(5000);}catch{}var w=Stopwatch.StartNew();while(w.ElapsedMilliseconds<12000){p.Refresh();if(p.HasExited)return false;IntPtr hwnd=p.MainWindowHandle;if(hwnd!=IntPtr.Zero){SetForegroundWindow(hwnd);if(GetForegroundWindow()==hwnd)return true;}Thread.Sleep(300);}return false;}
  IntPtr FindOwnWindow(string[] titles,bool exact=false){
   Assert(host!=null&&!host.HasExited,"Тестовый процесс отсутствует");
   IntPtr found=IntPtr.Zero;uint pidWanted=(uint)host.Id;
   EnumWindows(delegate(IntPtr hwnd,IntPtr unused){uint pid;GetWindowThreadProcessId(hwnd,out pid);if(pid!=pidWanted||!IsWindowVisible(hwnd))return true;var title=new StringBuilder(512);GetWindowText(hwnd,title,title.Capacity);if(titles.Any(t=>exact?String.Equals(title.ToString(),t,StringComparison.Ordinal):title.ToString().StartsWith(t,StringComparison.Ordinal))){found=hwnd;return false;}return true;},IntPtr.Zero);
   return found;
  }
  IntPtr WaitOwnWindow(string[] titles,bool visible){var w=Stopwatch.StartNew();while(w.ElapsedMilliseconds<15000){var hwnd=FindOwnWindow(titles);if((hwnd!=IntPtr.Zero)==visible)return hwnd;Thread.Sleep(250);}throw new TimeoutException(visible?"Не найдено видимое окно тестового процесса":"Тестовое окно не закрылось");}
  // Render only an isolated test process window, never capture desktop pixels.
  static bool OwnVisibleWindow(IntPtr hwnd,uint expectedPid){
   uint pid;return hwnd!=IntPtr.Zero&&expectedPid!=0&&IsWindow(hwnd)&&IsWindowVisible(hwnd)&&GetWindowThreadProcessId(hwnd,out pid)!=0&&pid==expectedPid;
  }
  static bool LooksRendered(Bitmap b){
   // A coarse blank/solid render rejection, not an aesthetic or content test.
   var colors=new HashSet<int>();
   for(int y=1;y<=24;y++)for(int x=1;x<=32;x++){
    colors.Add(b.GetPixel(x*(b.Width-1)/33,y*(b.Height-1)/25).ToArgb());
    if(colors.Count>=3)return true;
   }
   return false;
  }
  static Bitmap RenderOwnWindow(IntPtr hwnd,uint pid,int width,int height){
   Bitmap b=null;bool keep=false;
   try{
    if(!OwnVisibleWindow(hwnd,pid))return null;
    b=new Bitmap(width,height,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
    using(var g=Graphics.FromImage(b)){
     g.Clear(Color.Black);IntPtr dc=g.GetHdc();bool ok;
     try{ok=PrintWindow(hwnd,dc,0);}finally{g.ReleaseHdc(dc);}
     if(!ok)return null;
    }
    CaptureRect r;
    if(!OwnVisibleWindow(hwnd,pid)||!GetWindowRect(hwnd,out r)||r.R-r.L!=width||r.B-r.T!=height||!LooksRendered(b))return null;
    keep=true;return b;
   }catch{return null;}
   finally{if(!keep&&b!=null)b.Dispose();}
  }
  string SaveNativePreview(IntPtr hwnd,string label){
   try{
    if(!sandbox||host==null||host.HasExited)return "отрисовка пропущена: нет своего тестового процесса";
    uint pid=(uint)host.Id;
    if(!OwnVisibleWindow(hwnd,pid))return "отрисовка пропущена: окно не принадлежит тестовому процессу или невидимо";
    CaptureRect raw;if(!GetWindowRect(hwnd,out raw))return "отрисовка пропущена: размер неизвестен";
    var r=Rectangle.FromLTRB(raw.L,raw.T,raw.R,raw.B);
    if(r.Width<64||r.Height<64||r.Width>8192||r.Height>8192||(long)r.Width*r.Height>12000000)return "отрисовка пропущена: неподдерживаемый размер";
    // PrintWindow is synchronous; do not let an unresponsive window block diagnostics indefinitely.
    var task=Task.Factory.StartNew(()=>RenderOwnWindow(hwnd,pid,r.Width,r.Height),CancellationToken.None,TaskCreationOptions.None,TaskScheduler.Default);
    if(!task.Wait(2500)){
     task.ContinueWith(t=>{if(t.Status==TaskStatus.RanToCompletion&&t.Result!=null)t.Result.Dispose();else if(t.IsFaulted)t.Exception.Handle(e=>true);},TaskScheduler.Default);
     return "отрисовка пропущена: превышено время PrintWindow";
    }
    using(var b=task.Result){
     if(b==null||!OwnVisibleWindow(hwnd,pid))return "отрисовка пропущена: пустой результат или окно изменилось";
     Directory.CreateDirectory(output);string file=label+".png";
     string path=Path.Combine(output,file),temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
     try{b.Save(temp,System.Drawing.Imaging.ImageFormat.Png);File.Move(temp,path);}
     finally{if(File.Exists(temp))File.Delete(temp);}
     return "отрисовка собственного окна "+file+" (не композиция экрана)";
    }
   }catch(Exception ex){return "отрисовка недоступна: "+ex.GetType().Name;}
  }
  // Only after the isolated Sandbox guard and connection to our own test host.
  [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
  [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd,IntPtr dc);
  [DllImport("gdi32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool BitBlt(IntPtr dest,int x,int y,int width,int height,IntPtr src,int sx,int sy,uint op);
  string CompositePreview(Rectangle bounds,string label){
   if(!sandbox||!hostReady||host==null||host.HasExited||!String.Equals(Environment.UserName,"WDAGUtilityAccount",StringComparison.OrdinalIgnoreCase))return "композиция пропущена: только чистый Sandbox";
   if(bounds.Width<64||bounds.Height<64||bounds.Width>8192||bounds.Height>8192||(long)bounds.Width*bounds.Height>16000000)return "композиция пропущена: размер";
   try{
    using(var b=new Bitmap(bounds.Width,bounds.Height,System.Drawing.Imaging.PixelFormat.Format24bppRgb)){
     using(var g=Graphics.FromImage(b)){
      IntPtr src=GetDC(IntPtr.Zero);if(src==IntPtr.Zero)throw new InvalidOperationException("Screen DC unavailable");
      try{IntPtr dest=g.GetHdc();try{if(!BitBlt(dest,0,0,b.Width,b.Height,src,bounds.X,bounds.Y,0x40CC0020u))throw new InvalidOperationException("BitBlt: "+Marshal.GetLastWin32Error());}finally{g.ReleaseHdc(dest);}}finally{ReleaseDC(IntPtr.Zero,src);}
     }
     if(!LooksRendered(b))return "композиция пропущена: пустой кадр";
     string file=label+".png",path=Path.Combine(output,file),temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
     try{b.Save(temp,System.Drawing.Imaging.ImageFormat.Png);File.Move(temp,path);}finally{if(File.Exists(temp))File.Delete(temp);}
     return "снимок видимой композиции "+file+" (BitBlt с CAPTUREBLT; визуальная оценка вручную)";
    }
   }catch(Exception ex){return "композиция недоступна: "+ex.GetType().Name+" "+ex.Message;}
  }
  static readonly string[] WindowRenders={"Render_Start.png","Render_Search.png","Render_Explorer.png","Render_Snow_Explorer.png","Composite_Start.png","Composite_Search.png","Composite_Explorer.png","Composite_Snow_Open.png","Composite_Snow_Fall.png","Composite_Snow_Midfall.png","Composite_Snow_Landing.png","Composite_Snow_Closed.png","Composite_Taskbar_Hidden.png"};
  string VerifyWindowRenders(){
   var saved=WindowRenders.Where(f=>File.Exists(Path.Combine(output,f))).ToArray();
   var missing=WindowRenders.Take(3).Except(saved).ToArray();
   if(missing.Length>0)throw new Skipped("Не получены: "+String.Join(", ",missing)+"; доступны: "+(saved.Length==0?"нет":String.Join(", ",saved)));
   return "Получены изображения собственных окон Пуск, Поиск и Проводник; это отрисовка PrintWindow, не снимки рабочего стола и не визуальный тест";
  }
  string VerifyExplorerEdits(IntPtr hwnd,uint expectedPid){
   var edits=new List<IntPtr>();
   if(!OwnVisibleWindow(hwnd,expectedPid))throw new Skipped("Тестовое окно уже закрыто");
   EnumChildWindows(hwnd,delegate(IntPtr child,IntPtr unused){
    if(OwnVisibleWindow(child,expectedPid)){
     var name=new StringBuilder(128);GetClassName(child,name,name.Capacity);
     string cls=name.ToString();
     if(cls.Equals("Edit",StringComparison.OrdinalIgnoreCase)||cls.IndexOf(".EDIT.",StringComparison.OrdinalIgnoreCase)>=0)edits.Add(child);
    }return true;
   },IntPtr.Zero);
   Assert(edits.Count==2,"Ожидалось два видимых поля ввода, найдено "+edits.Count);
   var measured=new List<Rectangle>();
   foreach(IntPtr child in edits){
    CaptureRect er;Assert(GetWindowRect(child,out er),"Не удалось измерить поле");
    Rectangle edit=Rectangle.FromLTRB(er.L,er.T,er.R,er.B);
    Assert(edit.Width>0&&edit.Height>0,"Поле не имеет площади");
    Assert(!measured.Any(x=>x.IntersectsWith(edit)),"Поля адреса и фильтра перекрываются");measured.Add(edit);
    IntPtr parent=GetParent(child);bool reached=false;
    for(int depth=0;depth<16&&parent!=IntPtr.Zero;depth++){
     Assert(OwnVisibleWindow(parent,expectedPid),"Родитель поля не принадлежит тестовому окну");
     CaptureRect cr;var origin=new CapturePoint();
     Assert(GetClientRect(parent,out cr)&&ClientToScreen(parent,ref origin),"Недоступна геометрия родителя");
     var bounds=new Rectangle(origin.X,origin.Y,cr.R-cr.L,cr.B-cr.T);bounds.Inflate(1,1);
     Assert(bounds.Contains(edit),"Поле обрезано родителем: "+edit.Width+"x"+edit.Height+", родитель "+bounds.Width+"x"+bounds.Height);
     if(parent==hwnd){reached=true;break;}
     parent=GetParent(parent);
    }
    Assert(reached,"Поле не является дочерним элементом Проводника");
   }
   return "Адресная строка и фильтр: два видимых EDIT-контрола тестового процесса внутри клиентских областей всех родителей; текущее разрешение и DPI. Не подтверждает визуальную композицию.";
  }
  string VerifyExplorerDock(IntPtr hwnd,uint expectedPid){
   if(!OwnVisibleWindow(hwnd,expectedPid))throw new Skipped("Проводник уже закрыт");
   var screen=Screen.FromHandle(hwnd);
   IntPtr dock=FindOwnWindow(new[]{"DesktopScenes · Рабочая панель "+screen.DeviceName},true);
   if(dock==IntPtr.Zero||!OwnVisibleWindow(dock,expectedPid))throw new Skipped("Плавающая панель скрыта на этом дисплее");
   CaptureRect er,dr;
   Assert(GetWindowRect(hwnd,out er),"Не удалось измерить Проводник");
   Assert(GetWindowRect(dock,out dr),"Не удалось измерить панель");
   var e=Rectangle.FromLTRB(er.L,er.T,er.R,er.B);var d=Rectangle.FromLTRB(dr.L,dr.T,dr.R,dr.B);
   Assert(!e.IntersectsWith(d),"Плавающая панель перекрывает начальное положение окна");
   return "Начальное положение Проводника не перекрывает видимую панель своего монитора";
  }
  string OpenCloseNative(string id,string[] titles){
   Assert(sandbox&&host!=null&&!host.HasExited,"Нативные тестовые команды разрешены только собственному процессу Sandbox");
   string device=Str(Val(Obj(Arr(Val(Get("/api/desktop"),"monitors"))[0]),"device"));
   Assert(Req("/api/native","POST",new{id=id,device=device},token).Code==200,"Нативная команда не принята");
   IntPtr hwnd=WaitOwnWindow(titles,true);uint pid;GetWindowThreadProcessId(hwnd,out pid);Assert(pid==(uint)host.Id,"Окно принадлежит другому процессу");
   string captureName=id=="open_launcher"?"Start":id=="open_search"?"Search":"Explorer";
   string image=SaveNativePreview(hwnd,"Render_"+captureName);
   if(GetForegroundWindow()==hwnd)image+="; "+CompositePreview(Screen.FromHandle(hwnd).Bounds,"Composite_"+captureName);
   if(id=="open_custom_explorer"){
    Check("Проводник: поля не обрезаны родительскими контейнерами",()=>VerifyExplorerEdits(hwnd,pid),"Проверьте высоту панели адреса и поиска, ширину окна и масштаб Windows.");
    Check("Проводник: начальное окно не перекрывается плавающей панелью",()=>VerifyExplorerDock(hwnd,pid),"Проверьте резерв нижней рабочей области дисплея.");
   }
   Assert(PostMessage(hwnd,0x0010,IntPtr.Zero,IntPtr.Zero),"Не передана команда закрытия WM_CLOSE");
   WaitOwnWindow(titles,false);
   return "Win32 подтвердил видимое окно собственного процесса и его закрытие; "+image+"; визуальную оценку необходимо выполнить вручную";
  }
  string DistinctPopups(){
   Assert(sandbox&&host!=null&&!host.HasExited,"Допускается только тестовый процесс Sandbox");
   string device=Str(Val(Obj(Arr(Val(Get("/api/desktop"),"monitors"))[0]),"device"));
   string[] launcher={"DesktopScenes · Пуск"}, search={"DesktopScenes · Поиск"};
   try{
    Assert(Req("/api/native","POST",new{id="open_launcher",device=device},token).Code==200,"Команда Пуск не принята");
    WaitOwnWindow(launcher,true);
    Assert(Req("/api/native","POST",new{id="open_search",device=device},token).Code==200,"Команда Поиск не принята");
    var result=WaitOwnWindow(search,true);
    Assert(result!=IntPtr.Zero,"Не найдено окно Поиск");
    WaitOwnWindow(launcher,false);
    string image=SaveNativePreview(result,"Render_Search");
    if(GetForegroundWindow()==result)image+="; "+CompositePreview(Screen.FromHandle(result).Bounds,"Composite_Search");
    Assert(Req("/api/native","POST",new{id="open_launcher",device=device},token).Code==200,"Повторная команда Пуск не принята");
    WaitOwnWindow(launcher,true);WaitOwnWindow(search,false);
    return "Пуск и Поиск имеют разные заголовки и взаимно заменяются; "+image+"; пиксели не проверялись";
   }finally{
    try{var f=FindOwnWindow(launcher);if(f!=IntPtr.Zero)PostMessage(f,0x0010,IntPtr.Zero,IntPtr.Zero);}catch{}
    try{var f=FindOwnWindow(search);if(f!=IntPtr.Zero)PostMessage(f,0x0010,IntPtr.Zero,IntPtr.Zero);}catch{}
   }
  }
  string ForegroundEvidence(uint ownPid){
   var h=GetForegroundWindow();uint pid;GetWindowThreadProcessId(h,out pid);
   var cls=new StringBuilder(128);GetClassName(h,cls,cls.Capacity);CaptureRect r;
   var title=new StringBuilder(160);if(pid==ownPid)GetWindowText(h,title,title.Capacity);
   return (pid==ownPid?"свой процесс":"другой процесс")+" · "+cls.ToString()+(title.Length>0?" · "+title.ToString():"")+(GetWindowRect(h,out r)?" · "+(r.R-r.L)+"x"+(r.B-r.T):"");
  }
  static bool OwnPassiveForeground(uint ownPid){
   var h=GetForegroundWindow();uint pid;GetWindowThreadProcessId(h,out pid);if(pid!=ownPid)return false;
   var title=new StringBuilder(128);GetWindowText(h,title,title.Capacity);
   return title.ToString().StartsWith("DesktopScenes.Passive.",StringComparison.Ordinal);
  }
  static Dictionary<string,object> SnowStatusFor(Dictionary<string,object> capabilities,string device){
   return Arr(Val(capabilities,"snowDisplays")).Select(Obj).FirstOrDefault(x=>String.Equals(Str(Val(x,"device")),device,StringComparison.OrdinalIgnoreCase));
  }
  static void RequireSnowFrame(Dictionary<string,object> state,string phase,string fallback){
   Assert(state!=null,"Нет статуса выбранного монитора: "+fallback);
   string detail=Str(Val(state,"detail"));string kind=Str(Val(state,"phase"));
   if(kind=="paused"||kind=="disabled")throw new Skipped("Снег штатно приостановлен ("+phase+"): "+detail);
   Assert(Bool(Val(state,"measured")),"Нет свежих передач кадра ("+phase+"): "+detail);
  }
  string ObserveSnow(){
   Assert(sandbox&&host!=null&&!host.HasExited,"Допускается только тестовый процесс Sandbox");
   var r=Get("/api/desktop");var pref=Obj(Arr(Val(r,"monitors"))[0]);string dev=Str(Val(pref,"device"));
   if(!Bool(Val(pref,"snow"))||Str(Val(pref,"mode"))=="game")throw new Skipped("В текущем тестовом профиле снег выключен");
   string[] titles={"DesktopScenes · Проводник"};
   IntPtr window=IntPtr.Zero;
   try{
    Assert(Req("/api/native","POST",new{id="open_custom_explorer",device=dev},token).Code==200,"Команда Проводника не принята");
    window=WaitOwnWindow(titles,true);
    SetForegroundWindow(window);
    var focusWait=Stopwatch.StartNew();while(GetForegroundWindow()!=window&&focusWait.ElapsedMilliseconds<2500)Thread.Sleep(100);
    bool focusAtStart=GetForegroundWindow()==window;string foregroundStart=ForegroundEvidence((uint)host.Id);
    // HasMeasuredPresentations expires after five seconds: wait longer in each phase
    // so a previous phase's measured flag alone cannot satisfy this check.
    // Poll throughout the hold: passive focus takeover is a defect even if transient.
    string passiveFocus=null;var observation=Stopwatch.StartNew();
    Screen monitor=Screen.FromHandle(window);
    Rectangle monitorBounds=monitor.Bounds;
    Rectangle initialWork=monitor.WorkingArea;
    int expectedFloor=Math.Max(1,Math.Min(monitorBounds.Height-1,initialWork.Bottom-monitorBounds.Top-2));
    while(observation.ElapsedMilliseconds<6500){if(OwnPassiveForeground((uint)host.Id)&&passiveFocus==null)passiveFocus=ForegroundEvidence((uint)host.Id);Thread.Sleep(100);}
    var first=Obj(Val(Get("/api/desktop"),"capabilities"));string firstStats=Str(Val(first,"snowRenderStatus"));
    bool focusAtEnd=GetForegroundWindow()==window;string foregroundEnd=ForegroundEvidence((uint)host.Id);
    CaptureRect originalRoof;
    bool roofEligible=false;
    if(GetWindowRect(window,out originalRoof)){
     var wr=Rectangle.FromLTRB(originalRoof.L,originalRoof.T,originalRoof.R,originalRoof.B);
     var clipped=Rectangle.Intersect(wr,monitorBounds);
     roofEligible=clipped.Width>=105&&clipped.Height>=70&&wr.Top>=monitorBounds.Top+3&&wr.Top<=monitorBounds.Bottom-60;
    }
    string composition=CompositePreview(monitorBounds,"Composite_Snow_Open");
    string image=SaveNativePreview(window,"Render_Snow_Explorer");
    Assert(PostMessage(window,0x0010,IntPtr.Zero,IntPtr.Zero),"Не передана команда закрытия");
    WaitOwnWindow(titles,false);
    var afterWait=Stopwatch.StartNew();
    // Capture successive real composited stages rather than an early and an already melted frame.
    // Taller displays need longer to land at the model's bounded vertical speed.
    int landingAt=Math.Max(3300,(int)(monitorBounds.Height/430.0*1000)+1600);
    int endAt=Math.Max(6500,landingAt+2500);
    Action<int> hold=target=>{while(afterWait.ElapsedMilliseconds<target){
      if(OwnPassiveForeground((uint)host.Id)&&passiveFocus==null)passiveFocus=ForegroundEvidence((uint)host.Id);
      Thread.Sleep(50);
    }};
    hold(250);string fall=CompositePreview(monitorBounds,"Composite_Snow_Fall");
    hold(1150);string mid=CompositePreview(monitorBounds,"Composite_Snow_Midfall");
    hold(landingAt);string landing=CompositePreview(monitorBounds,"Composite_Snow_Landing");
    hold(endAt);string closed=CompositePreview(monitorBounds,"Composite_Snow_Closed");
    var after=Obj(Val(Get("/api/desktop"),"capabilities"));
    string lastStats=Str(Val(after,"snowRenderStatus"));
    Assert(passiveFocus==null,"Служебное окно перехватило фокус: "+passiveFocus);
    // Rendering errors are real failures, not masked by loss of focus.
    var firstState=SnowStatusFor(first,dev);var lastState=SnowStatusFor(after,dev);
    if(firstState!=null&&Str(Val(firstState,"phase"))=="error")throw new InvalidOperationException(Str(Val(firstState,"detail")));
    if(lastState!=null&&Str(Val(lastState,"phase"))=="error")throw new InvalidOperationException(Str(Val(lastState,"detail")));
    if(!focusAtStart||!focusAtEnd)throw new Skipped("Не подтверждён фокус Проводника в обеих точках измерения: "+foregroundStart+" / "+foregroundEnd+". Открыто: "+firstStats+"; закрыто: "+lastStats+"; "+image);
    RequireSnowFrame(firstState,"открыто",firstStats);RequireSnowFrame(lastState,"закрыто",lastStats);
    Check("Снег: отрыв накопленного слоя и оседание на рабочей области",()=>{
     var currentMonitor=Screen.AllScreens.FirstOrDefault(x=>String.Equals(x.DeviceName,monitor.DeviceName,StringComparison.OrdinalIgnoreCase));
     if(currentMonitor==null||currentMonitor.Bounds!=monitorBounds||currentMonitor.WorkingArea!=initialWork)
       throw new Skipped("Геометрия дисплея или рабочая область изменилась во время теста");
     Assert(Num(Val(firstState,"floorY"))==expectedFloor&&Num(Val(lastState,"floorY"))==expectedFloor,
       "Нижняя граница модели не соответствует рабочей области монитора (ожидается "+expectedFloor+")");
     if(!Bool(Val(firstState,"roofAttached"))){
       if(!roofEligible)throw new Skipped("Геометрия окна не допускает накопление снега");
       throw new InvalidOperationException("На подходящем активном окне не обнаружена крыша для накопления снега");
     }
     if(Num(Val(firstState,"roofBins"))==0)
       throw new Skipped("За отведённое время не накопился слой на крыше окна; физика отрыва проверяется отдельно");
     if(Num(Val(firstState,"releasedParticles"))>0)
       throw new Skipped("На первом замере ещё летели частицы предыдущего закрытия; повторите в чистой песочнице");
     long released=Num(Val(lastState,"releaseCount"))-Num(Val(firstState,"releaseCount"));
     long landed=Num(Val(lastState,"landedCount"))-Num(Val(firstState,"landedCount"));
     Assert(released>0,"Не обнаружен отрыв частиц после закрытия окна");
     Assert(landed>0&&landed<=released,"Не подтверждено оседание оторвавшегося слоя");
     Assert(Num(Val(lastState,"floorBins"))>0&&Convert.ToDouble(Val(lastState,"floorPeak"),CultureInfo.InvariantCulture)>0,
       "Нижний слой отсутствует");
     return "Модель: до закрытия "+Num(Val(firstState,"roofBins"))+" заполненных секций крыши; отрыв "+released+", осело "+landed+
       " частиц; "+Num(Val(lastState,"floorBins"))+" заполненных секций пола; высота нижней границы "+expectedFloor+
       " px. Это данные физики, не визуальная оценка. "+mid+"; "+landing;
    },"Проверьте стадию падения и оседание на нижней границе рабочего стола.");
    return "Передача кадров подтверждена; это не FPS монитора. Открыто: "+firstStats+"; закрыто: "+lastStats+"; "+composition+"; "+fall+"; "+closed;
   }finally{try{var f=FindOwnWindow(titles);if(f!=IntPtr.Zero)PostMessage(f,0x0010,IntPtr.Zero,IntPtr.Zero);}catch{}}
  }
  string LauncherFocusLoss(){
   Assert(sandbox&&host!=null&&!host.HasExited,"Допускается только тестовый процесс Sandbox");
   string device=Str(Val(Obj(Arr(Val(Get("/api/desktop"),"monitors"))[0]),"device"));
   string[] launcher={"DesktopScenes · Пуск"}, explorer={"DesktopScenes · Проводник"};
   IntPtr app=IntPtr.Zero,folder=IntPtr.Zero;
   try{
    Assert(Req("/api/native","POST",new{id="open_launcher",device=device},token).Code==200,"Команда Пуск не принята");
    app=WaitOwnWindow(launcher,true);
    SetForegroundWindow(app);
    var w=Stopwatch.StartNew();while(GetForegroundWindow()!=app&&w.ElapsedMilliseconds<2500)Thread.Sleep(100);
    if(GetForegroundWindow()!=app)throw new Skipped("Windows не передала фокус тестовому Пуску");
    Assert(Req("/api/native","POST",new{id="open_custom_explorer",device=device},token).Code==200,"Команда Проводника не принята");
    folder=WaitOwnWindow(explorer,true);
    SetForegroundWindow(folder);w.Restart();while(GetForegroundWindow()!=folder&&w.ElapsedMilliseconds<2500)Thread.Sleep(100);
    if(GetForegroundWindow()!=folder)throw new Skipped("Windows не передала фокус тестовому Проводнику");
    WaitOwnWindow(launcher,false);
    return "Пуск закрылся при передаче фокуса другому видимому окну собственного процесса; физический щелчок не имитировался";
   }finally{
    try{var f=FindOwnWindow(launcher);if(f!=IntPtr.Zero)PostMessage(f,0x0010,IntPtr.Zero,IntPtr.Zero);}catch{}
    try{var f=FindOwnWindow(explorer);if(f!=IntPtr.Zero)PostMessage(f,0x0010,IntPtr.Zero,IntPtr.Zero);}catch{}
   }
  }
  void ExpectForbiddenPost(string route,object body,string auth){
   string kind=auth==null?"без токена":"с неверным токеном";
   try{var response=Req(route,"POST",body,auth);Assert(response.Code==403,"Ожидался HTTP 403, получен "+response.Code);}
   catch(Exception ex){throw new InvalidOperationException("POST "+route+" ("+kind+"): "+ex.Message,ex);}
  }
  void FragmentedForbiddenPost(string badToken){
   // No legitimate action: this request is rejected even if a future regression bypasses auth.
   // Split the body after the headers to catch the original premature 403/connection reset.
   byte[] body=Encoding.UTF8.GetBytes("{\"id\":\"unknown_test_action\"}");
   using(var c=new TcpClient("127.0.0.1",Port)){
    c.ReceiveTimeout=5000;c.SendTimeout=5000;
    using(var stream=c.GetStream()){
     string hdr="POST /api/action HTTP/1.1\r\nHost: 127.0.0.1:"+Port+"\r\nContent-Type: application/json\r\nContent-Length: "+body.Length+"\r\n"+
      (badToken==null?"":"X-Desktop-Token: "+badToken+"\r\n")+"Connection: close\r\n\r\n";
     byte[] head=Encoding.ASCII.GetBytes(hdr);stream.Write(head,0,head.Length);
     Assert(!c.Client.Poll(150000,SelectMode.SelectRead),"Ответ или закрытие до получения тела");
     int part=body.Length/2;stream.Write(body,0,part);
     Assert(!c.Client.Poll(150000,SelectMode.SelectRead),"Ответ или закрытие до завершения тела");
     stream.Write(body,part,body.Length-part);
     string response=ReadLimited(stream,65536);
     Assert(response.StartsWith("HTTP/1.1 403 ",StringComparison.Ordinal),"Не получен полный ответ HTTP 403");
     int split=response.IndexOf("\r\n\r\n",StringComparison.Ordinal);
     Assert(split>=0,"Нет границы заголовков HTTP");
     var data=Json.Deserialize<Dictionary<string,object>>(response.Substring(split+4));
     Assert(Str(Val(data,"error"))=="token","Ответ не содержит отказ авторизации");
    }
   }
  }
  void SandboxChecks(){
   Check("Защита команд изменения от неверного токена и неизвестного дисплея",()=>{var body=new{id="unknown_test_action"};foreach(string route in new[]{"/api/action","/api/config","/api/desktop","/api/native"}){ExpectForbiddenPost(route,body,null);ExpectForbiddenPost(route,body,new string('0',64));}Assert(Req("/api/native","POST",new{id="open_launcher",device="invalid-diagnostic-display"},token).Code==400,"Неизвестный дисплей принят");Assert(Req("/api/native","POST",body,token).Code==400,"Неизвестная нативная команда принята");return "8 запросов без авторизации и 2 недопустимых нативных запроса отклонены";},"Проверьте обязательную авторизацию, идентификатор монитора и белый список.");
   Check("Отклонение POST с телом, переданным частями",()=>{FragmentedForbiddenPost(null);FragmentedForbiddenPost(new string('0',64));return "Два фрагментированных неавторизованных запроса получили полный HTTP 403";},"Проверьте ограниченное чтение тела перед закрытием TCP.");
   Check("Неавторизованная валидная конфигурация не изменяет ревизию",()=>{
    var r=ConfigResponse();long rev=Num(Val(r,"revision"));var original=Obj(Val(r,"config"));string before=Str(Val(original,"manual")),beforeMode=Str(Val(original,"mode"));
    var candidate=new Dictionary<string,object>(original);candidate["mode"]="manual";candidate["manual"]=before=="cs2"?"gta5":"cs2";
    var body=new{expectedRevision=rev,config=candidate};ExpectForbiddenPost("/api/config",body,null);ExpectForbiddenPost("/api/config",body,new string('0',64));
    var after=ConfigResponse();Assert(Num(Val(after,"revision"))==rev,"Изменена ревизия без авторизации");
    var saved=Obj(Val(after,"config"));Assert(Str(Val(saved,"manual"))==before&&Str(Val(saved,"mode"))==beforeMode,"Изменена конфигурация без авторизации");
    return "Два корректных по структуре запроса отклонены; ревизия и сцена не изменились";
   },"Сохраните обязательную проверку токена до декодирования и обработки команд.");
   Check("Нативный Пуск: открыть и закрыть настоящее окно",()=>OpenCloseNative("open_launcher",new[]{"DesktopScenes · Пуск","Пуск · приложения"}),"Проверьте работу нативной панели в интерактивной Windows Sandbox.");
   Check("Нативный обозреватель файлов: открыть и закрыть настоящее окно",()=>OpenCloseNative("open_custom_explorer",new[]{"DesktopScenes · Проводник","DesktopScenes · Файлы","Файлы · локальное пространство"}),"Проверьте работу нативного файлового окна в интерактивной Windows Sandbox.");
   Check("Нативный Пуск: закрытие при потере фокуса",LauncherFocusLoss,"Проверьте щелчок по рабочему столу и повторное нажатие Пуск вручную.");
   Check("Раздельные нативные окна Пуск и Поиск",DistinctPopups,"Проверьте переключение между Пуском и Поиском на доке.");
   Check("Автоскрытие панели Windows не доступно через HTTP",()=>{Assert(Req("/api/native","POST",new{id="toggle_taskbar"},token).Code==400,"Нативный API изменяет панель Windows");Assert(Req("/api/action","POST",new{id="toggle_taskbar"},token).Code==400,"API действий изменяет панель Windows");return "Команда автоскрытия доступна только в нативных настройках";},"Не включайте изменение панели задач через HTTP.");
   Check("Ручная игровая сцена и резервный монитор",()=>{var r=ConfigResponse();var c=Obj(Val(r,"config"));c["mode"]="manual";c["manual"]="cs2";c["source"]="1";long rev=SaveConfig(c,Num(Val(r,"revision")));var s=WaitStatus(x=>Num(Val(x,"revision"))==rev&&Str(Val(x,"scene"))=="cs2");int n=Arr(Val(s,"displays")).Length;Assert(Num(Val(s,"source"))<n,"Источник вне диапазона");if(n==1)Assert(Num(Val(s,"source"))==0,"Не сработал резервный выбор");Assert(Arr(Val(s,"keys")).Length==15,"Нет 15 клавиш");return "Ручной профиль активирован; источник валиден при "+n+" дисплеях";},"Проверьте обработку ревизии и источник монитора.");
   Check("Конфликт ревизии конфигурации",()=>{var r=ConfigResponse();var c=Obj(Val(r,"config"));long rev=Num(Val(r,"revision"));string initial=Str(Val(c,"manual"));c["manual"]=initial=="gta5"?"cs2":"gta5";Assert(Req("/api/config","POST",new{expectedRevision=rev-1,config=c},token).Code==409,"Устаревшая запись не отклонена");Assert(Str(Val(Obj(Val(ConfigResponse(),"config")),"manual"))==initial,"Сохраненная сцена перезаписана");return "HTTP 409, исходная сцена сохранена";},"Исправьте конкурентную запись настроек.");
   Check("Отклонение некорректных сцен и команд",()=>{var r=ConfigResponse();var c=Obj(Val(r,"config"));c["manual"]="unknown_unregistered_scene";Assert(Req("/api/config","POST",new{expectedRevision=Num(Val(r,"revision")),config=c},token).Code==400,"Неизвестная сцена принята");Assert(Req("/api/action","POST",new{id="arbitrary_unapproved_command"},token).Code==400,"Неизвестная команда принята");return "Два запроса отклонены HTTP 400";},"Проверьте белый список команд и валидацию профилей.");
   Check("Устаревшее действие и валидный слот без изменения оборудования",()=>{var r=ConfigResponse();var c=Obj(Val(r,"config"));c["mode"]="manual";c["manual"]="settings";c["source"]="auto";long rev=SaveConfig(c,Num(Val(r,"revision")));var s=WaitStatus(x=>Num(Val(x,"revision"))==rev&&Str(Val(x,"scene"))=="settings");var keys=Arr(Val(s,"keys"));int slot=Array.FindIndex(keys,k=>Str(Val(Obj(k),"id"))=="monitor1"&&Bool(Val(Obj(k),"enabled")));Assert(slot>=0,"Нет допустимого слота monitor1");string rawRev=rev.ToString(CultureInfo.InvariantCulture),rawSlot=slot.ToString(CultureInfo.InvariantCulture);Assert(Req("/api/action","POST",new{id="monitor1",slot=rawSlot,scene="cs2",revision=rawRev},token).Code==400,"Действие устаревшей сцены принято");s=WaitStatus(x=>Num(Val(x,"revision"))==rev&&Str(Val(x,"scene"))=="settings");Assert(Req("/api/action","POST",new{id="monitor1",slot=rawSlot,scene="settings",revision=rawRev},token).Code==200,"Актуальный слот не сработал");var after=WaitStatus(x=>Num(Val(x,"revision"))>rev&&Str(Val(x,"sourceMode"))=="0");Assert(Str(Val(after,"scene"))=="settings","Неожиданная сцена");return "Неверная сцена отклонена; актуальный слот сменил только источник";},"Проверьте привязку слота к сцене и ревизии.");
   Check("Настройка дисплея: сохранение, валидация, ревизия",()=>{var r=Get("/api/desktop");var first=Obj(Arr(Val(r,"monitors"))[0]);selectedDevice=Str(Val(first,"device"));long prev=Num(Val(r,"revision"));var edited=new Dictionary<string,object>(first);edited["mode"]=Str(Val(first,"mode"))=="design"?"media":"design";edited["accent"]=Str(Val(first,"accent"))=="#C6DAF0"?"#B8A2D9":"#C6DAF0";edited["dock"]=!Bool(Val(first,"dock"));edited["snow"]=!Bool(Val(first,"snow"));edited["widgets"]=!Bool(Val(first,"widgets"));configuredDesktopRevision=WriteDesktop(selectedDevice,edited,prev,200);Assert(configuredDesktopRevision>prev,"Ревизия рабочего стола не увеличилась");var p=PrefByDevice(Get("/api/desktop"),selectedDevice);Assert(UserContentEqual(edited,p),"Сохраненные значения не совпадают");selectedMode=Str(Val(p,"mode"));selectedAccent=Str(Val(p,"accent"));selectedDock=Bool(Val(p,"dock"));selectedSnow=Bool(Val(p,"snow"));selectedWidgets=Bool(Val(p,"widgets"));var invalid=new Dictionary<string,object>(p);invalid["accent"]="red";WriteDesktop(selectedDevice,invalid,configuredDesktopRevision,400);WriteDesktop(selectedDevice,edited,prev,409);Assert(UserContentEqual(p,PrefByDevice(Get("/api/desktop"),selectedDevice)),"Данные изменены после отказа");return "Пять безопасных параметров сохранены; неправильный акцент и старая ревизия отклонены";},"Проверьте API независимых настроек рабочих столов.");
   Check("Снег: успешные передачи кадров при открытии и закрытии Проводника",ObserveSnow,"Проверьте плавность визуально; низкая частота передач указывает на ограничение отрисовки или VM.");
   Check("Отрисовка собственных окон для визуального разбора",VerifyWindowRenders,"При отсутствии изображения откройте Start_VM_Visual.cmd и проверьте реальные окна вручную.");
   Check("Изоляция настроек двух физических/виртуальных дисплеев",()=>{var r=Get("/api/desktop");var prefs=Arr(Val(r,"monitors")).Select(Obj).ToArray();if(prefs.Length<2)throw new Skipped("Sandbox предоставил только один дисплей");var first=prefs[0];var second=prefs[1];string name=Str(Val(first,"device"));var edited=new Dictionary<string,object>(first);edited["mode"]=Str(Val(first,"mode"))=="work"?"desktop":"work";long rev=WriteDesktop(name,edited,Num(Val(r,"revision")),200);var updated=Get("/api/desktop");Assert(Num(Val(updated,"revision"))==rev&&UserContentEqual(edited,PrefByDevice(updated,name)),"Первый дисплей не изменен");Assert(UserContentEqual(second,PrefByDevice(updated,Str(Val(second,"device")))),"Изменились настройки второго дисплея");if(name==selectedDevice)selectedMode=Str(Val(edited,"mode"));return "Изменение первого дисплея не изменило второй";},"Подключите второй дисплей к изолированной виртуальной машине и повторите.");
   Check("Автосцена по имени настоящего процесса",()=>{var r=ConfigResponse();var c=Obj(Val(r,"config"));string exe=Path.GetFileName(Application.ExecutablePath).ToLowerInvariant();c["mode"]="auto";c["source"]="auto";Obj(Val(c,"bindings"))["gta5"]=exe;long rev=SaveConfig(c,Num(Val(r,"revision")));dummy=Launch(Application.ExecutablePath,"--dummy-window");if(!FocusDummy(dummy))throw new Skipped("Windows не предоставил фокус тестовому окну; повторите в активном окне Sandbox");var s=WaitStatus(x=>Num(Val(x,"revision"))==rev&&Str(Val(x,"scene"))=="gta5"&&Arr(Val(x,"displays")).Any(d=>Str(Val(Obj(d),"process"))==exe));Assert(Str(Val(s,"mode"))=="auto","Автоматический режим не активирован");return "Создано настоящее тестовое окно, его EXE вызвал профиль GTA V; игру не запускали";},"Оставьте окно Sandbox активным и проверьте обнаружение процесса.");
   StopOwned(dummy);dummy=null;
   Check("Сохранение профиля и параметров после перезапуска",()=>{var r=ConfigResponse();var c=Obj(Val(r,"config"));c["mode"]="manual";c["manual"]="rdr2";SaveConfig(c,Num(Val(r,"revision")));string old=token;hostReady=false;StopOwned(host);host=null;host=Launch(hostExe,"--diagnostics");Connect(host,old);var fresh=Obj(Val(ConfigResponse(),"config"));Assert(Str(Val(fresh,"manual"))=="rdr2","Выбранная сцена потеряна");Assert(Str(Val(Obj(Val(fresh,"bindings")),"gta5"))==Path.GetFileName(Application.ExecutablePath).ToLowerInvariant(),"Привязка процесса потеряна");WaitStatus(x=>Str(Val(x,"scene"))=="rdr2");Assert(Req("/api/status",auth:old).Code==403,"Старый токен принят");if(!String.IsNullOrWhiteSpace(selectedDevice)&&selectedMode!=null){var p=PrefByDevice(Get("/api/desktop"),selectedDevice);Assert(Str(Val(p,"mode"))==selectedMode&&Str(Val(p,"accent"))==selectedAccent&&Bool(Val(p,"dock"))==selectedDock&&Bool(Val(p,"snow"))==selectedSnow&&Bool(Val(p,"widgets"))==selectedWidgets,"Настройки дисплея потеряны");}return "Режим и привязка сохранены, токен обновлен; проверены записанные параметры дисплея";},"Проверьте атомарную запись и чтение настроек.");
  }
  // Observe only genuine native Explorer taskbar windows; do not send them messages.
  sealed class TaskbarObservation { public IntPtr Handle; public int ProcessId; public long ProcessStart; public string ClassName; public bool Visible; }
  static TaskbarObservation[] ObserveTaskbars(){
   var found=new List<TaskbarObservation>();int session;
   using(var self=Process.GetCurrentProcess())session=self.SessionId;
   string explorer=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe");
   EnumWindows(delegate(IntPtr h,IntPtr data){
    try{
     var cls=new StringBuilder(128);if(GetClassName(h,cls,cls.Capacity)==0)return true;
     string name=cls.ToString();if(name!="Shell_TrayWnd"&&name!="Shell_SecondaryTrayWnd")return true;
     uint pid;GetWindowThreadProcessId(h,out pid);if(pid==0)return true;
     using(var p=Process.GetProcessById((int)pid)){
      if(p.HasExited||p.SessionId!=session||!String.Equals(p.ProcessName,"explorer",StringComparison.OrdinalIgnoreCase)||!String.Equals(p.MainModule.FileName,explorer,StringComparison.OrdinalIgnoreCase))return true;
      uint confirmedPid;if(!IsWindow(h)||GetWindowThreadProcessId(h,out confirmedPid)==0||confirmedPid!=pid)return true;
      found.Add(new TaskbarObservation{Handle=h,ProcessId=(int)pid,ProcessStart=p.StartTime.ToUniversalTime().Ticks,ClassName=name,Visible=IsWindowVisible(h)});
     }
    }catch{}return true;
   },IntPtr.Zero);
   return found.ToArray();
  }
  static bool SameTaskbar(TaskbarObservation a,TaskbarObservation b){return a.Handle==b.Handle&&a.ProcessId==b.ProcessId&&a.ProcessStart==b.ProcessStart&&a.ClassName==b.ClassName;}
  static bool WaitTaskbars(Func<TaskbarObservation[],bool> condition,Process running,int timeoutMs){
   var watch=Stopwatch.StartNew();int stable=0;
   while(watch.ElapsedMilliseconds<timeoutMs){
    if(running!=null&&running.HasExited)return false;
    if(condition(ObserveTaskbars())){if(++stable>=4)return true;}else stable=0;
    Thread.Sleep(250);
   }
   return false;
  }
  static void TerminateTaskbarTestHost(Process p){
   Assert(p!=null,"Нет собственного тестового процесса");
   if(!p.HasExited)p.Kill();
   Assert(p.WaitForExit(5000),"Собственный тестовый процесс не завершился");
  }
  void SandboxTaskbarChecks(){
   TaskbarObservation[] baseline=null;bool startedNormal=false,observedHidden=false;
   const string advice="Используйте только чистую Windows Sandbox. При необходимости закройте песочницу; не завершайте Explorer на основном ПК.";
   Check("Sandbox · штатные панели физически скрыты при обычном запуске",()=>{
    Assert(sandbox&&String.Equals(Environment.UserName,"WDAGUtilityAccount",StringComparison.OrdinalIgnoreCase)&&hostReady&&host!=null&&!host.HasExited,"Требуется собственный процесс в чистой Windows Sandbox");
    // Guest_Test.cmd always maps these directories and compiles in disposable TEMP.
    string work=Path.GetFullPath(Path.GetDirectoryName(hostExe));
    string temp=Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)+Path.DirectorySeparatorChar;
    if(!Directory.Exists(@"C:\VMInput")||!Directory.Exists(@"C:\VMOutput")||!work.StartsWith(temp,StringComparison.OrdinalIgnoreCase)||!Path.GetFileName(work).StartsWith("DesktopScenesFull_",StringComparison.Ordinal))throw new Skipped("Тест скрытия допускается только в отдельном временном запуске Guest_Test.cmd");
    // The existing suite has already completed all screenshot and persistence checks.
    // Stop only processes launched by this tester, not Explorer or unrelated instances.
    StopOwned(dummy);dummy=null;TerminateTaskbarTestHost(host);host.Dispose();host=null;
    var baselineWatch=Stopwatch.StartNew();TaskbarObservation[] previous=null;int stable=0;
    while(baselineWatch.ElapsedMilliseconds<4000){
     var observed=ObserveTaskbars();
     if(observed.Any(x=>x.ClassName=="Shell_TrayWnd"&&x.Visible)){
      stable=previous!=null&&previous.Length==observed.Length&&previous.All(a=>observed.Any(b=>SameTaskbar(a,b)&&a.Visible==b.Visible))?stable+1:1;
      if(stable>=4){baseline=observed;break;}previous=observed;
     }else{previous=null;stable=0;}
     Thread.Sleep(250);
    }
    if(baseline==null)throw new Skipped("Не подтверждено стабильное исходное видимое окно Shell_TrayWnd настоящего Explorer; скрытие не запускалось");
    Assert(!HasPort(),"Локальный порт занят после остановки тестового модуля");
    Assert(!File.Exists(Path.Combine(DataDir,"taskbar-visible.txt")),"Неожиданный параметр отображения штатной панели; используйте новую Sandbox");
    var screens=Screen.AllScreens.Select(x=>new{device=x.DeviceName,mode="desktop",dock=true,snow=false,widgets=true,accent="#8CBCE9",wallpaper="",revision=1}).ToArray();
    Assert(screens.Length>0,"Нет дисплеев для изолированного теста");
    // Replace only our own isolated test preferences after the old diagnostic host has stopped.
    File.WriteAllText(Path.Combine(DataDir,"desktop-preferences.json"),Json.Serialize(screens),Utf8);
    File.WriteAllText(Path.Combine(DataDir,"profiles.json"),File.ReadAllText(Path.Combine(BaseDir,"default-config.json")),Utf8);
    string oldToken=token;host=Launch(hostExe,"");Assert(host!=null,"Не запущен собственный модуль");startedNormal=true;Connect(host,oldToken);
    var originals=baseline.Where(x=>x.Visible).ToArray();
    observedHidden=WaitTaskbars(now=>now.Length>0&&now.All(x=>!x.Visible)&&baseline.All(a=>now.Any(b=>SameTaskbar(a,b)&&!b.Visible)),host,15000);
    Assert(observedHidden,"Исходные штатные панели не были все скрыты (IsWindowVisible) либо процесс завершился за 15 секунд");
    return originals.Length+" исходных видимых окон Explorer стали невидимыми; все обнаруженные штатные панели скрыты в четырёх последовательных наблюдениях (не просто автоскрытие); "+CompositePreview(Screen.PrimaryScreen.Bounds,"Composite_Taskbar_Hidden");
   },advice);
   Check("Sandbox · штатная панель не появляется при наведении на нижний край",()=>{
    if(!observedHidden||!startedNormal||host==null||host.HasExited)throw new Skipped("Штатные панели не были подтверждены скрытыми");
    Point saved=Cursor.Position,last=saved;int samples=0;bool moved=false;
    try{
     foreach(var screen in Screen.AllScreens){
      Rectangle b=screen.Bounds;last=new Point(b.Left+b.Width/2,b.Bottom-1);
      Cursor.Position=last;moved=true;
      var timer=Stopwatch.StartNew();while(timer.ElapsedMilliseconds<1500){
       if(Cursor.Position!=last)throw new Skipped("Песочница не удержала указатель на нижней кромке; повторите без движения мыши");
       var now=ObserveTaskbars();Assert(now.Length>0&&now.All(x=>!x.Visible)&&baseline.All(a=>now.Any(b2=>SameTaskbar(a,b2)&&!b2.Visible)),"Штатная панель появилась при наведении либо изменилась её идентичность");
       Assert(!host.HasExited,"Тестовый процесс неожиданно завершился");samples++;Thread.Sleep(60);
      }
     }
     Assert(samples>0,"Нет наблюдений на нижней кромке");return samples+" наблюдений IsWindowVisible при удержании курсора на нижней кромке каждого монитора. Мгновенные вспышки между измерениями визуально не исключены.";
    }finally{if(moved&&Cursor.Position==last)Cursor.Position=saved;}
   },advice);
   Check("Sandbox · восстановление штатных панелей при аварийном завершении",()=>{
    if(!startedNormal||host==null||baseline==null)throw new Skipped("Обычный тестовый запуск скрытия не выполнялся");
    bool crashedByTester=!host.HasExited;TerminateTaskbarTestHost(host);host.Dispose();host=null;
    var originals=baseline.Where(x=>x.Visible).ToArray();
    bool restored=WaitTaskbars(now=>baseline.All(a=>now.Any(b=>SameTaskbar(a,b)&&a.Visible==b.Visible)),null,12000);
    Assert(restored,"Не все исходные окна Explorer вернули исходную видимость за 12 секунд");
    if(!observedHidden||!crashedByTester)throw new Skipped("Видимость исходных панелей подтверждена; полное скрытие или принудительное завершение собственного процесса не наблюдалось");
    return originals.Length+" исходных видимых окон Explorer восстановили IsWindowVisible после принудительного завершения только собственного хоста; четыре последовательных наблюдения, без ручного показа окон.";
   },advice);
  }
  void DeferredChecks(){
   if(!sandbox){Skip("Команды записи, переключение сцен и перезапуск","Производственный запуск рассчитан только на чтение, рабочее состояние не изменено","Запустите Start_VM_Test.cmd для отдельного чистого экземпляра Windows Sandbox для интеграционных испытаний.");Skip("Проверка изоляции настроек дисплеев записью","Сохранение настроек реального ПК запрещено в этом режиме","Используйте изолированное тестирование.");Skip("Создание и закрытие нативных окон","Только чтение; не меняем рабочий стол","Запустите изолированные испытания.");}
   Skip("Визуальная проверка Dock, Пуск, Проводник, снег","Тест модели и вызов Win32 API не доказывают реальный внешний вид, отсутствие мерцания или правильность hit testing","Откройте интерфейс на двух мониторах и проверьте масштабирование, открытие и закрытие окон; нативные диагностические проверки указаны отдельно.");
   Skip("Изменение громкости, микрофона и обоев","Не меняем настройки устройства даже в диагностике","Проверить вручную на изолированной Windows с поддерживаемым устройством.");
   Skip("Физические клавиши Stream Deck","Наличие файлов и ответы API не доказывают работу оборудования","Подключите реальный Stream Deck и проверяйте переключение клавиш.");
   Skip("VPN-трафик и подключение HAPP","Диагностика не переключает VPN и не обращается к внешним сервисам","Выполните ручную проверку HAPP.");
   Skip("Запуск настоящих игр и проверка всех аккумуляторов","Не запускаем игры и не генерируем фиктивную телеметрию","Проверяйте на реальном ПК с поддерживаемым GPU и периферией.");
   Skip("Интерактивное DOM-отображение 7 разделов","В этом автономном EXE проверена структура HTML; модельные Node-тесты поставляются отдельно","Запустите дополнительные тесты JavaScript при наличии Node.js и проверьте реальные окна браузера.");
  }
  void Report(int exit){
   Directory.CreateDirectory(output);
   int pass=results.Count(x=>x.status=="PASS"),fail=results.Count(x=>x.status=="FAIL"),skip=results.Count(x=>x.status=="SKIP");
   string outcome=exit==1?"FAIL":exit==2?"INCOMPLETE":skip>0?"PASS WITH SKIPS":"PASS";
   int profileSkips=results.Count(x=>x.status=="SKIP"&&x.name.IndexOf("Stream Deck command coverage:",StringComparison.Ordinal)>=0);
   var model=new {schema=2,release="0.3.4",profileCommandSkips=profileSkips,startedUtc=started.ToString("o"),finishedUtc=DateTime.UtcNow.ToString("o"),durationMs=entire.ElapsedMilliseconds,mode=sandbox?"sandbox":"read-only",os=Environment.OSVersion.VersionString,clr=Environment.Version.ToString(),bitness=Environment.Is64BitOperatingSystem?64:32,outcome=outcome,exitCode=exit,pass=pass,fail=fail,skip=skip,checks=results};
   File.WriteAllText(Path.Combine(output,"report.json"),Json.Serialize(model),Utf8);
   var text=new StringBuilder();text.AppendLine("ОТЧЕТ ДИАГНОСТИКИ WINDOWS").AppendLine("Версия: "+model.release+" | Режим: "+model.mode+" | "+model.startedUtc).AppendLine("Итог: "+outcome+" | PASS="+pass+" FAIL="+fail+" SKIP="+skip).AppendLine("Код выхода: "+exit+" | длительность: "+model.durationMs+" мс").AppendLine("SKIP означает недоступность или отсутствие испытания, это не PASS.").AppendLine("SKIP команд Stream Deck (неполное покрытие реализации): "+profileSkips+"; прочие SKIP: "+(skip-profileSkips)).AppendLine();
   foreach(var r in results){text.AppendLine(r.status+" — "+r.name+" ("+r.durationMs+" мс)").AppendLine("  "+r.evidence);if(!String.IsNullOrWhiteSpace(r.recommendation))text.AppendLine("  Что делать: "+r.recommendation);}
   File.WriteAllText(Path.Combine(output,"report.txt"),text.ToString(),Utf8);
   var h=new StringBuilder("<!doctype html><html lang='ru'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>Отчет диагностики Windows</title><style>*{box-sizing:border-box}body{margin:0;background:#101820;color:#e7eff7;font:15px 'Segoe UI',Arial,sans-serif}main{max-width:1100px;margin:auto;padding:28px}h1{margin:0 0 12px;font-size:30px}.sub{color:#a8bdcd}.summary{display:flex;gap:10px;flex-wrap:wrap;margin:24px 0}.card{padding:15px 20px;border:1px solid #34495a;border-radius:16px;background:#1c2a35}.count{font-size:28px;display:block}table{width:100%;border-collapse:collapse;background:#18242e;border-radius:12px;overflow:hidden}th,td{text-align:left;padding:12px;border-bottom:1px solid #324553;vertical-align:top}th{background:#243646;color:#d2e8f6}.pass{color:#7cdbad}.fail{color:#ff9a98}.skip{color:#f4d18a}.evidence{color:#c5d5e1}small{display:block;color:#9ab0c0;margin-top:6px}@media(max-width:650px){main{padding:14px}th,td{padding:7px}}</style></head><body><main><h1>Отчет диагностики Windows</h1>");
   h.Append("<p class='sub'>Режим: ").Append(H(model.mode)).Append(" · ").Append(H(model.startedUtc)).Append(" · ").Append(model.durationMs).Append(" мс</p><h2>").Append(H(outcome)).Append("</h2><div class='summary'>");
   foreach(var entry in new[]{Tuple.Create("pass","PASS",pass),Tuple.Create("fail","FAIL",fail),Tuple.Create("skip","SKIP",skip)})h.Append("<div class='card ").Append(entry.Item1).Append("'><span class='count'>").Append(entry.Item3).Append("</span>").Append(entry.Item2).Append("</div>");
   h.Append("</div><p>SKIP — функция недоступна либо испытание не проводилось. Это не успешная проверка.</p><p>SKIP команд Stream Deck (неполное покрытие реализации): ").Append(profileSkips).Append("; прочие SKIP: ").Append(skip-profileSkips).Append(".</p><table><thead><tr><th>Статус</th><th>Проверка</th><th>Доказательство и рекомендация</th><th>мс</th></tr></thead><tbody>");
   foreach(var r in results){h.Append("<tr><td class='").Append(r.status.ToLowerInvariant()).Append("'>").Append(H(r.status)).Append("</td><td>").Append(H(r.name)).Append("</td><td class='evidence'>").Append(H(r.evidence));if(!String.IsNullOrWhiteSpace(r.recommendation))h.Append("<small>").Append(H(r.recommendation)).Append("</small>");h.Append("</td><td>").Append(r.durationMs).Append("</td></tr>");}
   h.Append("</tbody></table>");
   h.Append("<h2>Отрисовка собственных окон</h2><p>Render_*.png — результат PrintWindow. Composite_*.png — снимок видимой композиции только в Sandbox, с попыткой захвата слоёв. Снимки помогают визуальной оценке, но сами по себе не доказывают плавность.</p>");
   foreach(string image in WindowRenders)if(File.Exists(Path.Combine(output,image)))h.Append("<p><a style='color:#9ed3ff' href='").Append(H(image)).Append("'>").Append(H(image)).Append("</a></p>");
   h.Append("</main></body></html>");File.WriteAllText(Path.Combine(output,"report.html"),h.ToString(),Utf8);
   Console.WriteLine("Итог: "+outcome+"; PASS="+pass+" FAIL="+fail+" SKIP="+skip+"; отчет: "+output);
  }
  static string H(string s){return WebUtility.HtmlEncode(s??"");}
  int Run(string[] args){
   output=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DesktopScenesDiagnostics",DateTime.Now.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8));
   hostExe=Path.Combine(BaseDir,"DesktopScenes.exe");
   for(int i=0;i<args.Length;i++){if(args[i]=="--sandbox")sandbox=true;else if(args[i]=="--out"&&i+1<args.Length)output=Path.GetFullPath(args[++i]);else if(args[i]=="--host"&&i+1<args.Length)hostExe=Path.GetFullPath(args[++i]);else if(args[i]=="--timeout"&&i+1<args.Length){int seconds;if(!Int32.TryParse(args[++i],out seconds)||seconds<15||seconds>120)throw new ArgumentException("Таймаут: 15–120 секунд");deadline=seconds*1000;}else throw new ArgumentException("Неизвестный аргумент. Используйте --sandbox, --out, --host, --timeout.");}
   if(new[]{"report.html","report.json","report.txt"}.Concat(WindowRenders).Any(x=>File.Exists(Path.Combine(output,x))))output=Path.Combine(output,"Run_"+DateTime.Now.ToString("yyyyMMdd_HHmmss")+"_"+Guid.NewGuid().ToString("N").Substring(0,8));
   try{
    StaticChecks();
    if(!sandbox)PcHardwareChecks();
    if(sandbox){
     Check("Безопасное изолированное окружение и запуск нативного модуля",()=>{Assert(String.Equals(Environment.UserName,"WDAGUtilityAccount",StringComparison.OrdinalIgnoreCase),"Полные тесты допускаются только внутри Windows Sandbox");Assert(!Directory.Exists(DataDir),"Обнаружены прежние данные приложения. Закройте Sandbox и откройте новый экземпляр");Assert(!HasPort(),"Локальный порт уже занят");Assert(File.Exists(hostExe),"Нет исполняемого файла");host=Launch(hostExe,"--diagnostics");Connect(host);return "Чистая гостевая учетная запись, свободный порт, собственный тестовый процесс и новый токен";},"Закройте Sandbox и создайте новую чистую песочницу; не используйте этот режим на рабочем ПК.");
    }else{
     Check("Подключение к уже работающей программе (только чтение)",()=>{if(!File.Exists(SessionPath)&&!HasPort())throw new Skipped("Прикладной модуль не запущен");Connect(null);return "Подключение к localhost установлено; изменения не отправляются";},"Запустите основной модуль Start.cmd и повторите проверку.");
    }
    if(hostReady){LiveChecks();if(sandbox){SandboxChecks();SandboxTaskbarChecks();}else PcBridgeChecks();}
    else Skip("Интеграционные проверки Windows","Программа не предоставила доступный сеанс; результаты не имитируются","Запустите приложение либо исправьте ошибку сборки.");
    DeferredChecks();
   }catch(Exception e){Add("Диагностический процесс","FAIL",e.GetType().Name+": "+e.Message,"Проверьте report.txt и журналы сборки.");}
   finally{if(sandbox){StopOwned(dummy);StopOwned(host);}}
   int exit=results.Any(x=>x.status=="FAIL")?1:!hostReady?2:0;
   Report(exit);return exit;
  }
  [STAThread] static int Main(string[] args){
   try{if(!SetProcessDpiAwarenessContext(new IntPtr(-4)))SetProcessDPIAware();}catch{try{SetProcessDPIAware();}catch{}}
   if(args.Length==1&&args[0]=="--dummy-window"){Application.EnableVisualStyles();using(var form=new Form{Text="Тестовое окно определения сцены — не игра",Width=820,Height=440,StartPosition=FormStartPosition.CenterScreen,TopMost=true,BackColor=Color.FromArgb(20,36,54),ForeColor=Color.White}){form.Controls.Add(new Label{Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleCenter,Text="Диагностика: тестовое окно",Font=new Font("Segoe UI",18,FontStyle.Regular)});form.Shown+=(s,e)=>form.Activate();Application.Run(form);}return 0;}
   Console.OutputEncoding=Utf8;try{return new Tester().Run(args);}catch(Exception ex){Console.Error.WriteLine("Не удалось сформировать отчет: "+ex.GetType().Name+" "+ex.Message);return 2;}
  }
 }
}
