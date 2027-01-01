using System;
using System.Collections.Generic;
using FairyStereo.Release;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using FairyStereoWidget;
using FairyStereo.Desktop.Ipc;
using FairyStereo.Desktop.Runtime;
using P=FairyStereo.Ipc.StereoIpcProtocol;

static partial class Race23 {
  static readonly string root=AppDomain.CurrentDomain.BaseDirectory;
  static string dir,lease,hold;
  static ManualUi ui;
  static StereoPage page;
  static SharedMemoryBus bus;
  static readonly SemaphoreSlim files=(SemaphoreSlim)typeof(StereoIpcClient).GetField("leaseFiles",BindingFlags.Static|BindingFlags.NonPublic).GetValue(null);
  static void Need(bool ok,string why){if(!ok)throw new Exception(why);}
  static void Init(string id){
    Need(Path.GetFileName(id)==id && id.StartsWith("case-"),"id");
    dir=Path.Combine(root,id); Directory.CreateDirectory(dir);
    lease=Path.Combine(dir,P.LeaseFileName);
    IOPlan.Reset(dir);ui=new ManualUi();SynchronizationContext.SetSynchronizationContext(ui);
    page=new StereoPage(); page.Load(); bus=new SharedMemoryBus(dir);Need(bus.Ready,"map");
  }
  static void Wait(Func<bool> ready,string s){
    var clock=Stopwatch.StartNew();
    while(!ready() && clock.ElapsedMilliseconds<7000){ui.Pump();Thread.Sleep(1);}
    ui.Pump();Need(ready(),s);
  }
  static void Signal(string key,string data){
    string f=Path.Combine(dir,key); File.WriteAllText(f+".tmp",data); File.Move(f+".tmp",f);
  }
  static bool Seen(string key){return File.Exists(Path.Combine(dir,key));}
  static void Press(){Need(page.Ui.ToggleButton.Press(),"press");}
  static void Abrupt(){
    Signal("held",page.Key);
    Need(SpinWait.SpinUntil(()=>Seen("exit"),45000),"exit");
    // Exit this fixture only, without page unload or lease cleanup.
    Environment.Exit(55);
  }
  public static void Pause(string where){if(where==hold)Abrupt();}
  static void Child(string mode){
    Init("case-"+mode);
    if(mode=="initial")hold="payload";
    Press();Wait(()=>page.Running&&ui.active==0,"starting");
    Need(new LeaseMonitor(lease,page.Key,bus).Alive(),"worker control");
    if(mode=="odd"||mode=="payload"){hold=mode;page.Pulse(true);throw new Exception("hook");}
    if(mode=="writer"){
      IOPlan.Hold("write");page.Pulse(true);Wait(()=>IOPlan.reached>0,"file writer");
    }
    Abrupt();
  }
  static string image=Path.Combine(root,"Fixture25.exe"),worker=Path.Combine(root,"Helper25.exe");
  static string[] modes={"normal","odd","payload","writer","initial","proof"};
  static string F(string mode,string name){return Path.Combine(root,"case-"+mode,name);}
  static void Check(bool ok,string id){Need(ok,id);Console.WriteLine("PASS "+id);}
  static bool Busy(string file){
    try{using(File.Open(file,FileMode.Open,FileAccess.Read,FileShare.None))return false;}
    catch(IOException e){return (e.HResult&65535)==32;}
  }
  static void Parent(){
    var children=new Dictionary<string,Process>();
    var keys=new Dictionary<string,string>();
    string marker="sentinel";
    try{
      foreach(var m in modes){
        var p=Process.Start(new ProcessStartInfo(image,"child "+m){UseShellExecute=false,WindowStyle=ProcessWindowStyle.Hidden,CreateNoWindow=true});
        children.Add(m,p);
        Need(SpinWait.SpinUntil(()=>File.Exists(F(m,"held"))||p.HasExited,5000)&&!p.HasExited,"child "+m);
        string k=keys[m]=File.ReadAllText(F(m,"held"));
        Need(k.Length==32&&Busy(F(m,P.ShmFileName)),"map");
        if(m!="initial")Need(Busy(F(m,P.LeaseProof(k))),"proof");
        if(m=="writer")Need(Busy(F(m,"stereo-lease-io.lock")),"writer lock");
        File.WriteAllText(F(m,marker),"unrelated");
        Console.WriteLine("READY "+m+" "+p.Id+" "+p.StartTime.ToUniversalTime().Ticks);
#if FIX
        Observe(m,p,k);
#endif
      }
#if FIX
      Thread.Sleep(8250);
      ActiveChecks();
#endif
      foreach(var m in modes){
        var p=children[m];File.WriteAllText(F(m,"exit"),"1");Need(p.WaitForExit(5000)&&p.ExitCode==55,"exit");
        Need(!Busy(F(m,P.ShmFileName))&&!File.Exists(F(m,P.LeaseProof(keys[m]))),"kernel release");
        if(m!="initial")Need(!Busy(F(m,"stereo-lease-io.lock")),"gate");
        if(m=="proof")File.WriteAllBytes(F(m,P.LeaseProof(keys[m])),new byte[0]);
      }
#if FIX
      EarlyChecks();
#endif
      Thread.Sleep(8300);
      using(var log=new StreamWriter(Path.Combine(root,"baseline.csv"))){
        log.WriteLine("mode,pid,exit,seq,age_ms,lease,proof,verdict");
        foreach(var m in modes){
          var data=File.ReadAllBytes(F(m,P.ShmFileName));
          int seq=P.ReadInt32(data,4);
          long age=StereoIpcClient.UtcNowMs()-P.ReadInt64(data,8);
          Need(age>=8000&&P.DecodeToken(data,20)==keys[m],"stale");
          Need(((seq&1)!=0)==(m=="odd"||m=="payload"||m=="initial"),"phase");
          string result=LeaseCutover.TrySwitch(F(m,""),image,worker,()=>{throw new Exception("wrong commit");});
          Need(result==(m=="initial"?"mapping-not-stopped":m=="proof"?"proof-present":"file-present"),"verdict "+result);
          log.WriteLine(string.Join(",",new object[]{m,children[m].Id,children[m].ExitCode,seq,age,File.Exists(F(m,P.LeaseFileName)),File.Exists(F(m,P.LeaseProof(keys[m]))),result}));
        }
      }
      Check(true,"R24-blocked-6");
#if FIX
      RecoverAll(keys);
#endif
    }finally{
      foreach(var pair in children){
        var p=pair.Value;
        if(!p.HasExited&&Directory.Exists(F(pair.Key,""))){File.WriteAllText(F(pair.Key,"exit"),"1");p.WaitForExit(5000);}
        p.Dispose();
      }
    }
  }
  static int Main(string[] args){
    try{
      if(args.Length==1&&args[0]=="hold"){
        int pid=Process.GetCurrentProcess().Id;
        File.WriteAllText(Path.Combine(root,"alive"+pid),"1");
        return SpinWait.SpinUntil(()=>File.Exists(Path.Combine(root,"end"+pid)),5000)?0:1;
      }
      if(args.Length==2&&args[0]=="child"&&Array.IndexOf(modes,args[1])>=0)Child(args[1]);
      else if(args.Length==1&&args[0]=="parent")Parent();
      else return 2;
      return 0;
    }catch(Exception e){Console.WriteLine("ABORT "+e);return 1;}
  }
}
