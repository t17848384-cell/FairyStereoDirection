using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Reflection;
using FairyStereoWidget;
using FairyStereo.Desktop.Ipc;
using FairyStereo.Desktop.Runtime;
using P=FairyStereo.Ipc.StereoIpcProtocol;

static class Gates {
 static TaskCompletionSource<bool> after,remove;
 public static volatile bool held,written;
 public static void Setup(bool waitWrite){
   after=waitWrite?new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously):null;
   remove=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
   held=written=false;
 }
 public static Task Written(){var x=after;if(x==null)return Task.CompletedTask;written=true;return x.Task;}
 public static Task Delete(){var x=remove;if(x==null)return Task.CompletedTask;held=true;return x.Task;}
 public static void FinishWrite(){var x=after;after=null;if(x!=null)x.SetResult(true);}
 public static void FinishDelete(){var x=remove;remove=null;if(x!=null)x.SetResult(true);}
}
static class Recover {
 static string root=AppDomain.CurrentDomain.BaseDirectory,folder,lease,level,scenario,key;
 static ManualUi ui;static StereoPage page;static LeaseMonitor monitor;static SharedMemoryBus bus;
 static StreamWriter log;static Stopwatch clock;static int ok,bad;static bool sleep;static long delay;static int calls;
 static readonly SemaphoreSlim files=(SemaphoreSlim)typeof(StereoIpcClient).GetField("leaseFiles",BindingFlags.NonPublic|BindingFlags.Static).GetValue(null);
 static void Need(bool b,string s){if(!b)throw new Exception(scenario+" "+s);}
 static void Check(bool b,string s){if(b)ok++;else bad++;Console.WriteLine((b?"PASS ":"FAIL ")+scenario+" "+s);}
 static void Until(Func<bool> f,string s,int ms=4000){
    var t=Stopwatch.StartNew();
    while(!f()&&t.ElapsedMilliseconds<ms){ui.Pump();if(sleep){long now=Stamp();Thread.Sleep(1);delay+=Stamp()-now;calls++;}else Thread.Yield();}
    ui.Pump();Need(f(),s);
 }
 static void Init(string name,bool mapping=false){
   scenario=name;folder=Path.Combine(root,name);Directory.CreateDirectory(folder);
   lease=Path.Combine(folder,P.LeaseFileName);level=Path.Combine(folder,P.LevelsFileName);
   if(!mapping)Directory.CreateDirectory(Path.Combine(folder,P.ShmFileName));
   IOPlan.Reset(folder);Gates.FinishWrite();Gates.FinishDelete();
   bus=new SharedMemoryBus(folder);Need(bus.Ready==mapping,"shm fault");
   ui=new ManualUi();SynchronizationContext.SetSynchronizationContext(ui);
   page=new StereoPage();page.Load();monitor=null;key=null;clock=Stopwatch.StartNew();
 }
 static void Start(bool mapping=false){
   Need(page.Ui.ToggleButton.Press(),"start click");
   Until(()=>page.Running,"start");
   Need(mapping==page.Ipc.ShmReady,"profile");
   key=page.Key;monitor=new LeaseMonitor(lease,key,bus);
   Need(monitor.Alive(),"live control");
 }
 static long Stop(){
   long t=Stopwatch.GetTimestamp();Need(page.Ui.ToggleButton.Press(),"stop click");
   long us=(Stopwatch.GetTimestamp()-t)*1000000/Stopwatch.Frequency;
   Need(!page.Running&&page.Key=="","stop state");return us;
 }
 static void Finish(){
   page.Unload();
   Until(()=>files.CurrentCount==1&&ui.active==0&&IOPlan.openReads==0,"drain");
   Need(ui.errors==0,"async exception");page.Ipc.Dispose();bus.Dispose();
 }
 static long Stamp(){return Stopwatch.GetTimestamp();}
 static long Us(long ticks){return ticks*1000000/Stopwatch.Frequency;}
 static void Level(){
   File.WriteAllText(level,key+" "+DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+" live 0.5 0 -1 256");page.Pulse();
 }
static readonly SemaphoreSlim slots=(SemaphoreSlim)typeof(StereoIpcClient).GetField("snapshotSlots",BindingFlags.NonPublic|BindingFlags.Static).GetValue(null);
 static long Diff(long later,long earlier){return later==0?-1:Us(later-earlier);}
 static void Run(string gate,string type,int rep,bool candidate){
   sleep=false;Init(gate+"-"+type+"-"+rep);
   Block.left=0; Block.rendered=0; IOPlan.cancels=0;
   bool coop=type=="ack"||type=="slow";
   Block[] blocks=new Block[2];string stale="";
   for(int i=0;i<2;i++){
      Start();stale=key;IOPlan.Hold(gate);
      var b=Block.current=blocks[i]=new Block{gate=IOPlan.barrier,type=type};
      Level();Until(()=>IOPlan.reached==1,"held");
      Need(!b.gate.Task.IsCompleted,"independent");
      b.stop=Stamp();Stop();b.returned=Stamp();
      Until(()=>files.CurrentCount==1&&!File.Exists(lease),"cleanup");b.deleted=Stamp();
      if(candidate)Until(()=>Interlocked.Read(ref b.called)>0,"notify");
      if(candidate&&type=="ack")Until(()=>ui.active==0&&slots.CurrentCount==2,"ack");
   }
   Need(blocks[0].gate!=blocks[1].gate,"aliased");
   int occupied=2-slots.CurrentCount;
   bool saturated=!(candidate&&type=="ack");
   Need(occupied==(saturated?2:0)&&ui.active==occupied,"bounded");
   Need(IOPlan.openReads==(gate=="read-level"?occupied:0),"held handles");
   IOPlan.target=""; Block.current=null;
   long start=Stamp();Start();long ready=Stamp();string latest=key;
   long at=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
   File.WriteAllText(level,key+" "+at+" live 0 0.7 1 512");
   long submitted=Stamp();page.Pulse();ui.Pump();
   bool before=page.Ui.LiveFrames==1;
   Need(before==!saturated,"capacity before release");
   int j=rep%2;
   long resume=Stamp();
   if(saturated){
     blocks[j].Release();
     Until(()=>slots.CurrentCount==1&&ui.active==1,"first drained");
     Need(page.Ui.LiveFrames==0&&page.Running&&key==page.Key,"first late callback");
     page.Pulse();
   }
   Until(()=>page.Ui.LiveFrames==1,"new first frame");
   long first=Block.rendered;
   string badge=page.Ui.Badge;int renders=page.Ui.Renders;
   long errors=page.Ipc.Exceptions;
   Need(page.Ui.Side=="R"&&Block.left==0&&page.Ui.LastSignal,"correct side");
   long flush=Stamp();blocks[1-j].Release();blocks[j].Release();
   Until(()=>ui.active==0&&IOPlan.openReads==0&&slots.CurrentCount==2,"second drained");
   long drained=Stamp();
   bool stable=page.Ui.Renders==renders&&page.Ui.Side=="R"&&page.Ui.Badge==badge&&page.Ui.LastSignal&&
      page.Ui.LiveFrames==1&&page.Key==latest&&page.Running&&errors==page.Ipc.Exceptions&&ui.errors==0;
   Need(stable,"last late callback");
   // Feed a foreign lease and a regressing time for the current lease. Neither may render left.
   File.WriteAllText(level,stale+" "+at+" live 0.8 0 -1 256");page.Pulse();Until(()=>ui.active==0,"foreign");
   File.WriteAllText(level,key+" "+(at-1)+" live 0.8 0 -1 512");page.Pulse();Until(()=>ui.active==0,"regression");
   Need(Block.left==0&&page.Ui.LiveFrames==1&&page.Key==latest,"stale frame");
   File.WriteAllText(level,key+" "+(at+1)+" live 0 0.75 1 512");page.Pulse();Until(()=>page.Ui.LiveFrames==2,"progress");
   Need(page.Ui.Side=="R"&&Block.left==0&&ui.errors==0&&monitor.Alive(),"progress");
   Need(IOPlan.cancels==(candidate?2:0),"cancels");
   Stop();Finish();Need(slots.CurrentCount==2,"slots");
   for(int i=0;i<2;i++){
     var b=blocks[i];
     log.WriteLine(string.Join(",",new object[]{scenario,gate,type,rep,i,Diff(b.returned,b.stop),Diff(b.called,b.stop),
       Diff(b.deleted,b.returned),Diff(b.done,b.called),occupied,before,Diff(ready,start),Diff(first,start),Diff(first,submitted),
       saturated?Diff(first,resume):-1,Diff(drained,flush),stable,Block.left,ui.errors,IOPlan.cancels,j}));
   }
   log.Flush();
   Check(stable&&before==(coop&&type=="ack")&&(!coop||IOPlan.cancels==2),"cancel_and_recover");
 }
 static int Main(string[] args){
   try{
     bool candidate=args[1]=="next";
     int n=int.Parse(args[0]);
     using(log=new StreamWriter(Path.Combine(root,"independent.csv"))){
       log.WriteLine("id,gate,behavior,rep,block,stop_us,cancel_notice_us,delete_after_stop_us,cancel_body_us,occupied,early_frame,start_us,start_to_first_us,submit_to_first_us,release_to_first_us,final_drain_us,stable,left,errors,cancels,release_first");
       for(int i=1;i<=n;i++)foreach(var g in new[]{"open-level","read-level"})
         foreach(var t in new[]{"ack","ignore","fault","slow"})Run(g,t,i,candidate);
     }
     Console.WriteLine("SUMMARY pass="+ok+" fail="+bad);
     return bad==(candidate?0:n*4)?0:2;
   }catch(Exception ex){Console.WriteLine("ABORT "+ex);return 1;}
 }
}
sealed class Block {
 public static Block current; public static long rendered;public static int left;
 public TaskCompletionSource<bool> gate;public string type;
 public long stop,called,returned,deleted,done;
 readonly ManualResetEventSlim go=new ManualResetEventSlim(false);
 public void Notify(){
    Interlocked.Exchange(ref called,Stopwatch.GetTimestamp());
    if(type=="slow")go.Wait(2000);
    if(type=="ack"||type=="slow")gate.TrySetCanceled();
    Interlocked.Exchange(ref done,Stopwatch.GetTimestamp());
 }
 public void Release(){
    go.Set();
    if(type=="slow"&&called!=0)return;
    if(type=="fault")gate.TrySetException(new IOException("late fault",unchecked((int)0x80070017)));
    else gate.TrySetResult(true);
 }
}
