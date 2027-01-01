using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using P = FairyStereo.Ipc.StereoIpcProtocol;

namespace FairyStereo.Release {
  public static partial class LeaseCutover {
    // Opt-in x64 recovery for one supervisor-owned local state directory.
    // Capture while the known launcher still owns the live UI. Never infer
    // process death from a PID lookup, file age, or a broken proof alone.
    public sealed class OrphanLease : IDisposable {
      readonly Process ui;
      readonly string root, image, worker, token;
      readonly Stopwatch quiet = new Stopwatch();
      const int GraceMs = 8000; // 6 s lifetime + 2 s clock allowance
      public OrphanLease(string directory, string oldUi, string oldWorker,
                         int pid, long startedUtcTicks, string session) {
        Guid id;
        if (IntPtr.Size != 8 || !Guid.TryParseExact(session,"N",out id) || id == Guid.Empty ||
            session != id.ToString("N")) throw new ArgumentException("identity");
        root = Path.GetFullPath(directory);
        image = Path.GetFullPath(oldUi);
        worker = Path.GetFullPath(oldWorker);
        token = session;
        if (root.StartsWith(@"\\") || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
          throw new ArgumentException("local directory");
        ui = Process.GetProcessById(pid);
        try {
          if (ui.Handle == IntPtr.Zero || ui.HasExited ||
              ui.StartTime.ToUniversalTime().Ticks != startedUtcTicks ||
              !String.Equals(ui.MainModule.FileName,image,StringComparison.OrdinalIgnoreCase) ||
              ui.HasExited) throw new ArgumentException("process identity");
        } catch { ui.Dispose(); throw; }
      }
      public void Dispose() { ui.Dispose(); }

      // Pin each artifact by handle while validating and renaming it. Never
      // replace a destination or rename a path looked up after validation.
      [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
      static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,
                                               uint mode,uint flags,IntPtr template);
      [DllImport("kernel32.dll", SetLastError=true)]
      static extern bool GetFileInformationByHandle(SafeFileHandle file,[Out] uint[] info);
      [DllImport("kernel32.dll", SetLastError=true)]
      static extern bool SetFileInformationByHandle(SafeFileHandle file,int type,byte[] info,int count);

      sealed class Item {
        public FileStream File;
        public string From, To;
        public bool Move(string name) {
          byte[] path = Encoding.Unicode.GetBytes(name);
          // x64 FILE_RENAME_INFO, ReplaceIfExists = FALSE, absolute path.
          byte[] data = new byte[20 + path.Length];
          BitConverter.GetBytes(path.Length).CopyTo(data,16);
          path.CopyTo(data,20);
          return SetFileInformationByHandle(File.SafeFileHandle,3,data,data.Length);
        }
      }
      static FileStream Existing(string name, Stack<FileStream> held) {
        var h = CreateFileW(name,0x80010000,0,IntPtr.Zero,3,0x00200000,IntPtr.Zero);
        if (h.IsInvalid) {
          int code = Marshal.GetLastWin32Error();
          h.Dispose();
          if (code == 2) return null;
          throw new IOException("cannot pin artifact " + code);
        }
        try {
          var stream = new FileStream(h,FileAccess.Read);
          held.Push(stream);
          return stream;
        } catch { h.Dispose(); throw; }
      }
      bool Valid(FileStream f,string name,long cutoff) {
        uint[] info = new uint[13];
        if (!GetFileInformationByHandle(f.SafeFileHandle,info) || info[10] != 1 ||
            (info[0] & 0x410) != 0) return false; // no directories, links or reparse points
        long written = ((long)info[6] << 32) | info[5];
        if (written <= 0 || written > DateTimeOffset.FromUnixTimeMilliseconds(cutoff).UtcDateTime.ToFileTimeUtc())
          return false;
        if (name == P.LeaseProof(token)) return f.Length == 0;
        if (name == P.ShmFileName) {
          if (f.Length != P.ShmSize) return false;
          byte[] b = new byte[P.LeaseRegionSize];
          f.Position = P.LeaseOffset;
          if (f.Read(b,0,b.Length) != b.Length) return false;
          long stamp = P.ReadInt64(b,8);
          return P.ReadInt32(b,0) == P.MagicLease && P.ReadInt32(b,4) > 0 &&
                 P.ReadInt32(b,56) == P.ProtocolVersion && P.DecodeToken(b,20) == token &&
                 stamp > 0 && stamp <= cutoff &&
                 (P.ReadInt32(b,16)==0 || P.ReadInt32(b,16)==1);
        }
        if (f.Length > 128) return false;
        using (var r = new StreamReader(f,Encoding.UTF8,true,128,true)) {
          string line = r.ReadToEnd().Trim();
          string key = P.ProofPrefix + token;
          return line == key || line == key + " fb8";
        }
      }

      // Activation remains disabled by the supervisor until a separate
      // TrySwitch succeeds. A partial rename can be retried in either direction
      // with the original witness. Never delete an artifact, even on failure.
      public string Isolate(bool restore) {
        lock (quiet) {
          if (!ui.HasExited) return "owner-live";
          if (!quiet.IsRunning) quiet.Start();
          if (quiet.ElapsedMilliseconds < GraceMs) return "cooldown";
          var held = new Stack<FileStream>();
          try {
            if (Running(image) || Running(worker)) return "running";
            held.Push(Pin(image)); held.Push(Pin(worker));
            if (Running(image) || Running(worker)) return "running";
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return "directory";
            try { held.Push(Pin(Path.Combine(root,"stereo-lease-io.lock"))); }
            catch (FileNotFoundException) { }
            string proof = P.LeaseProof(token);
            foreach (string path in Directory.GetFileSystemEntries(root,"stereo-live-*.lock"))
              if (Path.GetFileName(path) != proof) return "foreign-proof";
            long cutoff = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - GraceMs;
            var items = new List<Item>();
            bool found = false;
            foreach (string name in new[]{P.ShmFileName,P.LeaseFileName,proof}) {
              string a = Path.Combine(root,name), b = a + ".r25-" + token;
              FileStream active = Existing(a,held), saved = Existing(b,held);
              if (active != null && saved != null) return "collision";
              FileStream f = active ?? saved;
              if (f == null) continue;
              if (!Valid(f,name,cutoff)) return "unverified";
              if (name != proof) found = true;
              if (restore ? saved != null : active != null)
                items.Add(new Item {File=f, From=restore?b:a, To=restore?a:b});
            }
            if (!found) return "no-owner-record";
            if (items.Count == 0) return "already";
            for (int i=0;i<items.Count;i++) {
              if (items[i].Move(items[i].To)) continue;
              bool rolled = true;
              for (int j=i-1;j>=0;j--) rolled &= items[j].Move(items[j].From);
              return rolled ? "rolled-back" : "partial";
            }
            return restore ? "restored" : "isolated";
          } catch (IOException) { return "busy-or-unreadable"; }
          catch (UnauthorizedAccessException) { return "denied"; }
          catch (System.ComponentModel.Win32Exception) { return "unknown"; }
          finally { while (held.Count != 0) held.Pop().Dispose(); }
        }
      }
    }
  }
}
