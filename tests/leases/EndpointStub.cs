using System;
using FairyStereo.Desktop.Ipc;
namespace FairyStereo.Desktop.Ipc {
 static class TelemetryPublisher {
  public static long UtcNowMs(){return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();}
  public static void WriteFatalErrorSync(string root,SharedMemoryBus bus,string token){throw new Exception("fatal");}
 }
}
namespace FairyStereo.Desktop.Runtime {
 static class SessionRunner {
  public static void Run(string root,string req,string token,SharedMemoryBus shm){
    if(shm.Ready)throw new Exception("expected file only");
    Console.WriteLine("accepted "+token);
  }
 }
}
