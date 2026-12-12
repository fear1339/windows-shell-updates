using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace DesktopScenes {
 public sealed class DesktopMonitorPrefs {
  public string device{get;set;} public string mode{get;set;} public bool dock{get;set;} public bool snow{get;set;} public bool widgets{get;set;} public string accent{get;set;} public string wallpaper{get;set;} public long revision{get;set;}
  public DesktopMonitorPrefs(){mode="desktop";dock=true;snow=false;widgets=true;accent="#8CBCE9";wallpaper="";}
 }
 public sealed class DesktopWrite { public long expectedRevision{get;set;} public string device{get;set;} public DesktopMonitorPrefs prefs{get;set;} }
 public sealed class NativeAction { public string id{get;set;} public string device{get;set;} public int? value{get;set;} }
 public sealed class DesktopPrefSnapshot { public long revision{get;set;} public DesktopMonitorPrefs[] monitors{get;set;} }
 public sealed class FeatureCheck { public string name{get;set;} public string status{get;set;} public string message{get;set;} }
 public sealed class DesktopPreferences {
  readonly object gate=new object();readonly string path;long revision=1;
  Dictionary<string,DesktopMonitorPrefs> items=new Dictionary<string,DesktopMonitorPrefs>(StringComparer.OrdinalIgnoreCase);
  static readonly HashSet<string> modes=new HashSet<string>{"desktop","game","design","work","media"};
  static JavaScriptSerializer Json(){return new JavaScriptSerializer{MaxJsonLength=131072,RecursionLimit=16};}
  public DesktopPreferences(string file){
   path=file;
   try{if(!File.Exists(path)||new FileInfo(path).Length>131072)return;var saved=Json().Deserialize<DesktopMonitorPrefs[]>(File.ReadAllText(path));if(saved==null)return;
    foreach(var p in saved.Take(64))if(p!=null&&Valid(p.device,p)&&!items.ContainsKey(p.device))items[p.device]=Copy(p,0);
   }catch{}
  }
  public static bool ValidDevice(string key){return !String.IsNullOrWhiteSpace(key)&&key.Length<=128&&!key.Any(Char.IsControl);}
  public static bool Valid(string key,DesktopMonitorPrefs p){return ValidDevice(key)&&p!=null&&String.Equals(key,p.device,StringComparison.OrdinalIgnoreCase)&&modes.Contains(p.mode??"")&&Regex.IsMatch(p.accent??"","^#[0-9a-fA-F]{6}$")&&p.wallpaper!=null&&p.wallpaper.Length<=4096&&!p.wallpaper.Any(Char.IsControl);}
  static DesktopMonitorPrefs Copy(DesktopMonitorPrefs p,long rev){return new DesktopMonitorPrefs{device=p.device,mode=p.mode,dock=p.dock,snow=p.snow,widgets=p.widgets,accent=p.accent,wallpaper=p.wallpaper??"",revision=rev};}
  DesktopMonitorPrefs Find(string key){DesktopMonitorPrefs p;if(!items.TryGetValue(key,out p))p=new DesktopMonitorPrefs{device=key};return p;}
  public DesktopMonitorPrefs Get(string key){lock(gate){return Copy(Find(key),revision);}}
  public DesktopPrefSnapshot Snapshot(IEnumerable<string> connected){lock(gate){return new DesktopPrefSnapshot{revision=revision,monitors=connected.Where(ValidDevice).Distinct(StringComparer.OrdinalIgnoreCase).Select(k=>Copy(Find(k),revision)).ToArray()};}}
  void Commit(Dictionary<string,DesktopMonitorPrefs> next){
   if(next.Count>64)throw new InvalidOperationException("Too many saved display identities");
   string tmp=path+".tmp";File.WriteAllText(tmp,Json().Serialize(next.Values.ToArray()),new UTF8Encoding(false));
   if(File.Exists(path))File.Replace(tmp,path,null);else File.Move(tmp,path);items=next;revision++;
  }
  public int Save(string key,DesktopMonitorPrefs p,long expected,out long current){
   lock(gate){current=revision;if(expected!=revision)return 409;if(!Valid(key,p))return 400;var prev=Find(key);
    // Wallpaper cannot be assigned by HTTP or a stale editor; it can only be set after a native file dialog succeeds.
    if(!String.Equals(prev.wallpaper,p.wallpaper,StringComparison.Ordinal))return 400;
    var next=new Dictionary<string,DesktopMonitorPrefs>(items,StringComparer.OrdinalIgnoreCase);next[key]=Copy(p,0);Commit(next);current=revision;return 200;
   }
  }
  public void SaveWallpaper(string key,string wallpaper){lock(gate){var p=Copy(Find(key),0);p.wallpaper=wallpaper;if(!Valid(key,p))throw new ArgumentException("Invalid wallpaper path");var next=new Dictionary<string,DesktopMonitorPrefs>(items,StringComparer.OrdinalIgnoreCase);next[key]=p;Commit(next);}}
  public static string[] SelfTest(){
   var errors=new List<string>();string dir=Path.Combine(Path.GetTempPath(),"desktop-prefs-test-"+Guid.NewGuid().ToString("N"));
   try{Directory.CreateDirectory(dir);string file=Path.Combine(dir,"test.json");var store=new DesktopPreferences(file);var a=store.Get("test-a");var b=store.Get("test-b");long rev;
    if(!a.dock||a.snow||a.mode!="desktop")errors.Add("default preferences");
    a.mode="design";a.snow=true;a.accent="#112233";if(store.Save("test-a",a,a.revision,out rev)!=200)errors.Add("valid save");
    if(store.Get("test-b").mode!=b.mode||store.Get("test-b").snow!=b.snow)errors.Add("display isolation");
    if(store.Save("test-b",b,b.revision,out rev)!=409)errors.Add("stale revision");
    var bad=store.Get("test-b");bad.accent="javascript:";if(store.Save("test-b",bad,bad.revision,out rev)!=400)errors.Add("invalid color");
    var reload=new DesktopPreferences(file);if(reload.Get("test-a").mode!="design"||!reload.Get("test-a").snow||reload.Get("test-b").snow)errors.Add("persistence");
    var wp=reload.Get("test-a");wp.wallpaper="C:\\arbitrary.png";if(reload.Save("test-a",wp,wp.revision,out rev)!=400)errors.Add("wallpaper bypass");
   }catch(Exception e){errors.Add(e.GetType().Name+": "+e.Message);}finally{try{if(Directory.Exists(dir))Directory.Delete(dir,true);}catch{}}
   return errors.ToArray();
  }
 }
}
