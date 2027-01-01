using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using P=FairyStereo.Ipc.StereoIpcProtocol;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Core;
using Windows.UI.Xaml.Navigation;
using Windows.Storage;

sealed class ManualUi : SynchronizationContext {
 readonly ConcurrentQueue<Action> work=new ConcurrentQueue<Action>();
 public int active,errors;
 public override void OperationStarted(){active++;}
 public override void OperationCompleted(){active--;}
 public override void Post(SendOrPostCallback d,object state){work.Enqueue(()=>d(state));}
 public void Pump(){
   Action next;int limit=10000;
   while(work.TryDequeue(out next)){
     if(--limit<0)throw new Exception("event loop");
     try{next();}catch(Exception e){errors++;Console.WriteLine("ASYNC "+e.GetType().Name);}
   }
 }
 public void For(int ms){
   var clock=Stopwatch.StartNew();
   do{Pump();Thread.Sleep(1);}while(clock.ElapsedMilliseconds<ms);
   Pump();
 }
}
static class IOPlan { public static int cancels;
 public static volatile string target="";public static string dir;
 public static TaskCompletionSource<bool> barrier;
 public static volatile int reached; public static int launches,openReads,writeCount,deleteCount,levelReads;
 public static void Reset(string path){
   target="";dir=path;barrier=null;reached=launches=openReads=writeCount=deleteCount=levelReads=0;
   ApplicationData.Current=new ApplicationData();
   ApplicationData.Current.LocalFolder.Path=dir;
   Window.Current=new Window();
 }
 public static void Hold(string operation){
    target=operation;reached=0;barrier=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
 }
 public static Task Pause(string operation){
   if(target!=operation)return Task.CompletedTask;
   reached++;return barrier.Task;
 }
 public static void Release(bool fault=false){
   target="";
   if(fault)barrier.SetException(new IOException("injected storage error",unchecked((int)0x80070017)));
   else barrier.TrySetResult(true);
 }
}
namespace FairyStereo.Desktop.Ipc {
 static class TelemetryPublisher {public static long UtcNowMs(){return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();}}
}
namespace Windows.Storage {
 static class TestWinRt {
   // Cancel is a request. The Task completes only when storage returns.
   public static async Task<T> AsTask<T>(this Task<T> task,CancellationToken token){
     var gate=IOPlan.barrier;var witness=Block.current;
     if(task.IsCompleted||gate==null)return await task.ConfigureAwait(false);
     using(token.Register(()=>{
       Interlocked.Increment(ref IOPlan.cancels);
       if(witness!=null && witness.gate==gate)witness.Notify();
     }))return await task.ConfigureAwait(false);
   }
   public static Task AsTask(this Task t){return t;}
   public static Task<T> AsTask<T>(this Task<T> t){return t;}
 }
 enum CreationCollisionOption { OpenIfExists, ReplaceExisting }
 class LocalSettings {public Dictionary<string,object> Values=new Dictionary<string,object>();}
 class ApplicationData {
   public static ApplicationData Current=new ApplicationData();
   public StorageFolder LocalFolder=new StorageFolder();public LocalSettings LocalSettings=new LocalSettings();
 }
 class StorageFolder {
   public string Path;
   public async Task<StorageFile> TryGetItemAsync(string name){
     string p=System.IO.Path.Combine(Path,name);
     await IOPlan.Pause(name==P.LevelsFileName?"open-level":name==P.LeaseFileName?"open-lease":"open-stage");
     return File.Exists(p)?new StorageFile{Path=p}:null;
   }
   public async Task<StorageFile> CreateFileAsync(string name,CreationCollisionOption option){
     if(name!=P.LeaseFileName)throw new NotSupportedException(name);
     string p=System.IO.Path.Combine(Path,name);
     await IOPlan.Pause("create").ConfigureAwait(false);
     if(!File.Exists(p))using(File.Create(p)){}
     return new StorageFile{Path=p};
   }
 }
 class StorageFile {
    public string Path;
    public async Task DeleteAsync(){await IOPlan.Pause("delete");File.Delete(Path);IOPlan.deleteCount++;}
 }
 static class FileIO {
    public static async Task<string> ReadTextAsync(StorageFile f) {
      bool levels=Path.GetFileName(f.Path)==P.LevelsFileName;
      if(levels)IOPlan.levelReads++;
      // Keep a real handle throughout the asynchronous hold and preserve its original text.
      using(var file=new FileStream(f.Path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
      using(var reader=new StreamReader(file)){
        IOPlan.openReads++;
        try{
          string text=reader.ReadToEnd();
          await IOPlan.Pause(levels?"read-level":"read-lease").ConfigureAwait(false);
          return text;
        }finally{IOPlan.openReads--;}
      }
    }
    public static async Task WriteTextAsync(StorageFile f,string text){
      if(Path.GetFileName(f.Path)!=P.LeaseFileName)throw new NotSupportedException();
      await IOPlan.Pause("write").ConfigureAwait(false);
      File.WriteAllText(f.Path,text);IOPlan.writeCount++;
    }
 }
}
namespace Windows.ApplicationModel {
 static class FullTrustProcessLauncher {
   public static async Task LaunchFullTrustProcessForCurrentAppAsync(){IOPlan.launches++;await IOPlan.Pause("launch");}
 }
}
namespace Windows.UI { struct Color { public static Color FromArgb(byte a,byte r,byte g,byte b){return new Color();} } }
namespace Windows.UI.Core {
 public class CoreWindowEventArgs:EventArgs{}
 public class WindowActivatedEventArgs:EventArgs{}
 public enum CoreDispatcherPriority {Normal}
 public class Dispatch {
   public bool HasThreadAccess=true;
   public Task RunAsync(CoreDispatcherPriority unused,Action callback){callback();return Task.CompletedTask;}
 }
}
namespace Windows.UI.Xaml {
 public class RoutedEventArgs:EventArgs{}
 public enum ElementTheme{Dark}
 public class Window {
   public static Window Current=new Window();
   public event Action<object,WindowActivatedEventArgs> Activated;
   public event Action<object,CoreWindowEventArgs> Closed;
   public void Close(){if(Closed!=null)Closed(this,new CoreWindowEventArgs());}
   public void Activate(){if(Activated!=null)Activated(this,new WindowActivatedEventArgs());}
   public int Listeners{get{return (Activated==null?0:Activated.GetInvocationList().Length)+(Closed==null?0:Closed.GetInvocationList().Length);}}
 }
 public class DispatcherTimer {
   public TimeSpan Interval;public bool Running;
   public event Action<object,object> Tick;
   public void Start(){Running=true;}
   public void Stop(){Running=false;}
   public void Pulse(){if(Running&&Tick!=null)Tick(this,null);}
 }
}
namespace Windows.UI.Xaml.Controls {
 public class Page {
    protected ElementTheme RequestedTheme;
    protected object Background,Content;
    protected Dispatch Dispatcher=new Dispatch();
    public event Action<object,RoutedEventArgs> Loaded,Unloaded;
    public void Load(){Loaded(this,new RoutedEventArgs());}
    public void Unload(){Unloaded(this,new RoutedEventArgs());}
    protected virtual void OnNavigatedTo(NavigationEventArgs e){}
    protected virtual void OnNavigatedFrom(NavigationEventArgs e){}
    public void Leave(){OnNavigatedFrom(new NavigationEventArgs());}
 }
 public class Button {
   public string Content="开始";public bool IsEnabled=true;
   public event Action<object,RoutedEventArgs> Click;
   public bool Press(){if(!IsEnabled)return false;Click(this,new RoutedEventArgs());return true;}
 }
 public class Slider {
   public double Value=.5;public class Args{public double NewValue=.5;}public event Action<object,Args> ValueChanged;
   public void Change(){ValueChanged(this,null);}
 }
}
namespace Windows.UI.Xaml.Media {class SolidColorBrush{public SolidColorBrush(Windows.UI.Color c){}}}
namespace Windows.UI.Xaml.Navigation {public class NavigationEventArgs {public object Parameter;}}
namespace Microsoft.Gaming.XboxGameBar {
 enum XboxGameBarDisplayMode{Default,PinnedOnly}
 class XboxGameBarWidget {
  public XboxGameBarDisplayMode GameBarDisplayMode=XboxGameBarDisplayMode.Default;
  public event Action<XboxGameBarWidget,object> GameBarDisplayModeChanged;
  public void Change(){GameBarDisplayModeChanged(this,null);}
 }
}
namespace FairyStereoWidget {
 enum RadarColorTheme{ClassicRed}
 class Panel{public double MaxWidth,MaxHeight;}
 class RadarOverlayView {
    public Slider AlphaSlider=new Slider();
    public Button ToggleButton=new Button(),FbToggleButton=new Button(),PaletteButton=new Button(),DiagButton=new Button();
    public bool FbEnabled,LastSignal=false,LastHadResolved=false,HasActiveMarkers=false;
    public RadarColorTheme ColorTheme;public Panel Root=new Panel();
    public long PreviewUntilMs;public double HaloAlpha,PanSmooth;
    public int Renders,LiveFrames;
    public string Badge="",Side="-";
    public RadarOverlayView(double a,bool f,RadarColorTheme c){HaloAlpha=a;FbEnabled=f;ColorTheme=c;}
    public void SetColorTheme(RadarColorTheme c){ColorTheme=c;}
    public void SetBadgeText(string s){Badge=s;}
    public void UpdateAlphaLabel(double v){}
    public void ApplyPinnedMode(bool p){}
    public void RefreshLastState(bool running,bool pinned){}
    public void HideAllMarkers(){HasActiveMarkers=false;}
    public void RenderState(string title,string badge,double l,double r,double pan,bool signal,params object[] rest){
       Renders++;LastSignal=signal;Badge=badge;
       Side=l>0?"L":r>0?"R":"-";
       if(signal){LiveFrames++;if(Side=="L")Block.left++;Block.rendered=Stopwatch.GetTimestamp();}
    }
 }
 public sealed partial class StereoPage {
   void InitializeComponent(){}
   internal RadarOverlayView Ui{get{return view;}}
   internal StereoIpcClient Ipc{get{return ipc;}}
   internal string Key{get{return token;}}
   internal bool Running{get{return renderTimer.Running;}}
   internal void Pulse(bool due=false){if(due)nextLease=0;lastPollElapsed=-1000;renderTimer.Pulse();}
 }
}
