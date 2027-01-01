using System;
using System.Threading;
using System.IO;
using System.Diagnostics;
using FairyStereo.Release;
using FairyStereo.Desktop.Runtime;
using P=FairyStereo.Ipc.StereoIpcProtocol;
static class Negative {
 static string root=AppDomain.CurrentDomain.BaseDirectory;
 static string ui=Path.Combine(root,"ProbeUi24.exe"),worker=Path.Combine(root,"ProbeWorker24.exe");
 static int count;
 static void Need(bool ok,string s){if(!ok)throw new Exception(s);}
 static string Fresh(string name){string p=Path.Combine(root,name);Directory.CreateDirectory(p);return p;}
 static void Test(string p,string want){
   int c=0;
   string got=LeaseCutover.TrySwitch(p,ui,worker,()=>{c++;});
   Console.WriteLine(Path.GetFileName(p)+","+want+","+got+","+c);
   Need(want==got&&c==(want=="committed"?1:0),p);count++;
 }
 static void MainTest(){
   string name=Guid.NewGuid().ToString("N");
   string p=Fresh("empty");Test(p,"committed");
   Test(Path.Combine(root,"missing"),"state-unavailable");
   foreach(string kind in new[]{"legacy","tagged","proof","empty-lease"}){
     p=Fresh(kind);string f=Path.Combine(p,kind=="proof"?P.LeaseProof(name):P.LeaseFileName);
     string text=kind=="legacy"?name:kind=="tagged"?"v2:"+name:"";
     File.WriteAllText(f,text);
     Test(p,kind=="proof"?"proof-present":"file-present");
     Need(File.ReadAllText(f)==text,"changed");
   }
   p=Fresh("writer");
   using(File.Open(Path.Combine(p,"stereo-lease-io.lock"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))Test(p,"busy-or-unreadable");
   foreach(string kind in new[]{"zero","stopped","active","odd","negative","truncated","badmagic","badtoken","badversion","partialzero"}){
     p=Fresh(kind);var bytes=new byte[kind=="truncated"?64:P.ShmSize];
     if(kind!="zero"){
       P.WriteInt32(bytes,0,kind=="badmagic"?1:P.MagicLease);
       P.WriteInt32(bytes,4,kind=="odd"?3:kind=="negative"?-2:kind=="partialzero"?0:4);
       P.WriteInt32(bytes,16,kind=="active"?1:0);
       P.EncodeToken(kind=="badtoken"?"x":name,bytes,20);
       P.WriteInt32(bytes,56,kind=="badversion"?-1:P.ProtocolVersion);
     }
     File.WriteAllBytes(Path.Combine(p,P.ShmFileName),bytes);
     Test(p,kind=="zero"||kind=="stopped"?"committed":"mapping-not-stopped");
   }
   p=Fresh("callback");
   try{LeaseCutover.TrySwitch(p,ui,worker,()=>{throw new IOException("callback-failure");});throw new Exception("swallowed");}
   catch(IOException e){Need(e.Message=="callback-failure","message");}
   Test(p,"committed");
   p=Fresh("busy-worker");
   using(var ch=Process.Start(new ProcessStartInfo(worker,"hold"){UseShellExecute=false,WindowStyle=ProcessWindowStyle.Hidden,CreateNoWindow=true})){
     try{
       Need(SpinWait.SpinUntil(()=>File.Exists(Path.Combine(root,"ready")),4000),"ready");
       Test(p,"running");
     }finally{File.WriteAllText(Path.Combine(root,"release"),"1");Need(ch.WaitForExit(4000)&&ch.ExitCode==0,"release");}
   }
   p=Fresh("retained");string path=Path.Combine(p,P.LeaseFileName);
   var m=new LeaseMonitor(path,name,null);
   File.WriteAllText(path,"v2:"+name);
   Need(!m.Alive(),"absent proof");
   using(File.Open(Path.Combine(p,P.LeaseProof(name)),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None)){
     Need(m.Alive(),"live");
     File.WriteAllText(path,name);
     Need(!m.Alive(),"downgrade");
     File.WriteAllText(path,"v2:"+name+" extra");
     Need(!m.Alive(),"suffix");
     File.WriteAllText(path,"v2:"+name+" fb8");Need(m.Alive()&&m.FbEnabled,"restored");
   }
   Need(!m.Alive(),"accessible proof");
   Console.WriteLine("PASS gate="+count+" monitor=6");
 }
 static int Main(string[] a){
   try{
     if(a.Length>0){File.WriteAllText(Path.Combine(root,"ready"),"1");return SpinWait.SpinUntil(()=>File.Exists(Path.Combine(root,"release")),8000)?0:1;}
     MainTest();return 0;
   }catch(Exception e){Console.WriteLine("ABORT "+e);return 1;}
 }
}
