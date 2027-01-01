using System;
using System.IO;
using System.Threading;
using System.Diagnostics;
using System.Collections.Generic;
using System.Security.Cryptography;
using FairyStereoWidget;
using FairyStereo.Desktop.Runtime;
using P=FairyStereo.Ipc.StereoIpcProtocol;
using Witness=FairyStereo.Release.LeaseCutover.OrphanLease;
using FairyStereo.Release;

static partial class Race23 {
  static Dictionary<string,Witness> witnesses=new Dictionary<string,Witness>();
  static string[] reject={"busy-lock","active-proof","busy-map","foreign-token","foreign-proof","future-map","future-file","fresh-file","conflict","legacy","short","restore-conflict","interrupted","proof-alone","rollback","fileonly","newer-process"};
  static Dictionary<string,string> tokens=new Dictionary<string,string>();
  static string Hash(string path){
    using(var h=SHA256.Create())return BitConverter.ToString(h.ComputeHash(File.ReadAllBytes(path))).Replace("-","");
  }
  static void Observe(string m,Process p,string key){
    long ticks=p.StartTime.ToUniversalTime().Ticks;
    witnesses[m]=new Witness(F(m,""),image,worker,p.Id,ticks,key);
    if(m!="normal")return;
    foreach(string test in new[]{"pid","time","image"}){
      bool refused=false;
      try{
        using(var w=new Witness(F(m,""),test=="image"?worker:image,worker,test=="pid"?Process.GetCurrentProcess().Id:p.Id,test=="time"?ticks+1:ticks,key)){}
      }catch(ArgumentException){refused=true;}
      Check(refused,"identity-"+test);
    }
    foreach(var id in reject){
      string path=F(id,"");Directory.CreateDirectory(path);
      tokens[id]=key;
      witnesses[id]=new Witness(path,image,worker,p.Id,ticks,key);
      string other=Guid.NewGuid().ToString("N");
      string leasePath=F(id,P.LeaseFileName);
      if(id=="proof-alone")File.WriteAllBytes(F(id,P.LeaseProof(key)),new byte[0]);
      else{
        File.WriteAllText(leasePath,id=="legacy"?key:"v2:"+key);
        if(id=="future-file")File.SetLastWriteTimeUtc(leasePath,DateTime.UtcNow.AddHours(1));
        if(id=="foreign-proof")File.WriteAllBytes(F(id,P.LeaseProof(other)),new byte[0]);
        if(id=="active-proof")File.WriteAllBytes(F(id,P.LeaseProof(key)),new byte[0]);
        if(id=="conflict")File.WriteAllText(leasePath+".r25-"+key,"sentinel");
        var data=new byte[id=="short"?64:P.ShmSize];
        P.WriteInt32(data,0,P.MagicLease);P.WriteInt32(data,4,3);
        P.WriteInt64(data,8,StereoIpcClient.UtcNowMs()+(id=="future-map"?600000:0));
        P.WriteInt32(data,16,1);P.EncodeToken(id=="foreign-token"?other:key,data,20);
        P.WriteInt32(data,56,P.ProtocolVersion);if(id!="fileonly")File.WriteAllBytes(F(id,P.ShmFileName),data);
      }
    }
  }
  static void ActiveChecks(){
    foreach(var m in modes){
      long age;
      using(var fs=new FileStream(F(m,P.ShmFileName),FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)){
        fs.Position=8;
        using(var reader=new BinaryReader(fs))age=StereoIpcClient.UtcNowMs()-reader.ReadInt64();
      }
      Check(age>=8000 && witnesses[m].Isolate(false)=="owner-live"&&File.Exists(F(m,P.ShmFileName)),"expired-live-"+m+" age="+age);
    }
  }
  static void EarlyChecks(){
    foreach(var pair in witnesses)Need(pair.Value.Isolate(false)=="cooldown","cooldown "+pair.Key);
    Check(true,"cooldown-"+witnesses.Count);
  }
  public static void BeforeMove(string path,int index,string to){
    if(index==1&&Path.GetFileName(path)=="case-rollback")
      File.WriteAllText(to,"incoming-sentinel");
  }
  static void Controls(){
    foreach(var id in reject){
      Witness w=witnesses[id];
      var map=F(id,P.ShmFileName);var file=F(id,P.LeaseFileName);
      var proof=F(id,P.LeaseProof(tokens[id]));var suffix=".r25-"+tokens[id];
      if(id=="rollback"){
        var h1=Hash(map);var h2=Hash(file);
        string code=w.Isolate(false);
        Check(code=="rolled-back"&&Hash(map)==h1&&Hash(file)==h2&&!File.Exists(map+suffix)&&File.ReadAllText(file+suffix)=="incoming-sentinel",id+" "+code);continue;
      }
      if(id=="fileonly"){
        var h=Hash(file);
        Check(w.Isolate(false)=="isolated"&&Hash(file+suffix)==h&&w.Isolate(true)=="restored"&&Hash(file)==h,id);continue;
      }
      if(id=="newer-process"){
        foreach(var exe in new[]{image,worker}){
          using(var peer=Process.Start(new ProcessStartInfo(exe,"hold"){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden})){
            try{
              string flag=Path.Combine(root,"alive"+peer.Id);
              Need(SpinWait.SpinUntil(()=>File.Exists(flag),3500),"ready");
              string r=w.Isolate(false);
              Check(r=="running"&&File.Exists(map)&&File.Exists(file)&&!File.Exists(map+suffix),id+" "+Path.GetFileName(exe));
            }finally{
              File.WriteAllText(Path.Combine(root,"end"+peer.Id),"1");Need(peer.WaitForExit(4000)&&peer.ExitCode==0,"peer exit");
            }
          }
        }
        continue;
      }
      if(id=="interrupted"){
        string first=Hash(map),second=Hash(file);
        File.Move(map,map+suffix);
        Check(w.Isolate(false)=="isolated"&&Hash(map+suffix)==first&&Hash(file+suffix)==second
          &&w.Isolate(true)=="restored"&&Hash(map)==first&&Hash(file)==second,"interrupted-retry");continue;
      }
      if(id=="restore-conflict"){
        Need(w.Isolate(false)=="isolated","collision setup");
        string prior=Hash(map+suffix);
        File.WriteAllText(file,"new-session");
        Check(w.Isolate(true)=="collision"&&Hash(map+suffix)==prior&&File.ReadAllText(file)=="new-session"&&!File.Exists(map),id);continue;
      }
      if(id=="fresh-file")File.SetLastWriteTimeUtc(file,DateTime.UtcNow);
      string priorMap=File.Exists(map)?Hash(map):"",priorFile=File.Exists(file)?Hash(file):"";
      string status;
      string busy=id=="busy-map"?map:id=="busy-lock"?F(id,"stereo-lease-io.lock"):id=="active-proof"?proof:null;
      using(var f=busy==null?null:new FileStream(busy,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None)){
        status=w.Isolate(false);
      }
      string expected=busy!=null?"busy-or-unreadable":id=="foreign-proof"?"foreign-proof":id=="conflict"?"collision":id=="proof-alone"?"no-owner-record":"unverified";
      Check(status==expected&&!File.Exists(map+suffix)&&(priorMap==""||Hash(map)==priorMap)&&(priorFile==""||Hash(file)==priorFile)
        &&(id!="conflict"||File.ReadAllText(file+suffix)=="sentinel"),id+" "+status);
    }
  }
  static void RecoverAll(Dictionary<string,string> keys){
    Controls();
    using(var csv=new StreamWriter(Path.Combine(root,"recovery.csv"))){
      csv.WriteLine("mode,artifact,original,archive,restored");
      foreach(var m in modes){
        string key=keys[m],suffix=".r25-"+key;
        var originals=new Dictionary<string,string>();
        foreach(var name in new[]{P.LeaseFileName,P.ShmFileName,P.LeaseProof(key)})if(File.Exists(F(m,name)))originals[name]=Hash(F(m,name));
        var w=witnesses[m];
        string first=w.Isolate(false);Need(first=="isolated","isolation "+m+" "+first);
        Need(w.Isolate(false)=="already","repeat");
        var saved=new Dictionary<string,string>();
        foreach(var k in originals.Keys){
          Need(!File.Exists(F(m,k)),"source");
          saved[k]=Hash(F(m,k)+suffix);Need(saved[k]==originals[k],"archive");
        }
        string back=w.Isolate(true);Need(back=="restored"&&w.Isolate(true)=="already","undo "+back);
        foreach(var k in originals.Keys){
          string restored=Hash(F(m,k));Need(restored==originals[k],"restore");
          csv.WriteLine(m+","+k+","+originals[k]+","+saved[k]+","+restored);
        }
        csv.Flush();
        Need(w.Isolate(false)=="isolated","redo");
        int commits=0;
        Need(LeaseCutover.TrySwitch(F(m,""),image,worker,()=>{commits++;})=="committed"&&commits==1,"switch");
        Init("case-"+m);Press();Wait(()=>page.Running&&ui.active==0,"new");
        string fresh=page.Key;
        Need(fresh!=key&&new LeaseMonitor(lease,fresh,bus).Alive()&&!new LeaseMonitor(lease,key,bus).Alive(),"worker");
        bus.WriteTelemetry(fresh,StereoIpcClient.UtcNowMs(),P.StateLive,256,0,.8,.9,.9,.8,0,0,0,0);
        page.Pulse(true);Wait(()=>ui.active==0,"frame");
        Need(page.Ui.LiveFrames==1&&page.Ui.Side=="R"&&page.Running&&IOPlan.launches==1,"frame");
        string verdict=w.Isolate(true);
        Need(verdict!="restored"&&new LeaseMonitor(lease,fresh,bus).Alive(),"live restore");
        Press();Wait(()=>ui.active==0&&files.CurrentCount==1&&!File.Exists(lease),"stop");
        page.Unload();page.Ipc.Dispose();bus.Dispose();
        Need(ui.errors==0&&File.ReadAllText(F(m,"sentinel"))=="unrelated","sentinel");
        foreach(var k in originals.Keys)Need(Hash(F(m,k)+suffix)==originals[k],"persisted");
        Check(true,"resumed-"+m+" restore-live="+verdict);
      }
    }
    foreach(var w in witnesses.Values)w.Dispose();
  }
}
