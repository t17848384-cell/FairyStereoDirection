using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using FairyStereo.Ipc;
using Microsoft.Gaming.XboxGameBar;
using Windows.ApplicationModel;
using Windows.Storage;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace FairyStereoWidget {
  public sealed partial class StereoPage : Page {
    static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    readonly StereoIpcClient ipc = new StereoIpcClient();
    readonly RadarOverlayView view;
    // Keep UI polling bounded even on high refresh displays.
    readonly DispatcherTimer renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
    readonly Stopwatch sessionClock = new Stopwatch();
    readonly TrackRecord[] tmpTracks = new TrackRecord[StereoIpcProtocol.MaxTracks];
    readonly TrackFbRecord[] tmpTrackFbs = new TrackFbRecord[StereoIpcProtocol.MaxTracks];
    readonly MarkerLayout.WeakSide weakSide = new MarkerLayout.WeakSide();
    readonly MarkerLayout.BearingBridge bearingBridge = new MarkerLayout.BearingBridge();

    XboxGameBarWidget widget;
    bool loaded, starting, lastPinned;
    Window ownerWindow;
    string pollingToken;
    string token = "";
    long nextLease, lastUpdate, lastPollElapsed;
    int currentStream, lastTelemSeq, lastSingleFbSeq, lastMultiFbSeq;

    bool IsPinned {
      get {
        try { return widget != null && widget.GameBarDisplayMode == XboxGameBarDisplayMode.PinnedOnly; }
        catch (Exception ex) { ipc.RecordError("DisplayMode", ex); return false; }
      }
    }
    bool IsRunning { get { return token.Length != 0; } }

    public StereoPage() {
      InitializeComponent();
      RequestedTheme = ElementTheme.Dark;
      Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

      view = new RadarOverlayView(LoadHaloAlpha(), LoadFbSetting(), LoadColorTheme());
      Content = view.Root;

      view.AlphaSlider.ValueChanged += (s, ev) => {
        view.HaloAlpha = Math.Max(0.25, Math.Min(0.95, ev.NewValue / 100.0));
        view.UpdateAlphaLabel(ev.NewValue);
        SaveHaloAlpha(view.HaloAlpha);
        view.PreviewUntilMs = StereoIpcClient.UtcNowMs() + 2500;
        SyncPinnedMode();
        view.RefreshLastState(IsRunning, IsPinned);
      };

      view.PaletteButton.Click += (s, ev) => {
        RadarColorTheme next = (RadarColorTheme)(((int)view.ColorTheme + 1) % 3);
        view.SetColorTheme(next);
        SaveColorTheme(next);
        view.PreviewUntilMs = StereoIpcClient.UtcNowMs() + 2500;
        SyncPinnedMode();
        view.RefreshLastState(IsRunning, IsPinned);
      };

      view.FbToggleButton.Click += async (s, ev) => {
        bearingBridge.Clear();
        weakSide.Clear();
        view.FbEnabled = !view.FbEnabled;
        view.FbToggleButton.Content = view.FbEnabled ? "360° 定位 开" : "360° 定位 关";
        SaveFbSetting(view.FbEnabled);
        if (IsRunning) {
          string active = token;
          if (!ipc.WriteShmLease(active, true, view.FbEnabled)) { Stop(); return; }
          try {
            await ipc.WriteLeaseFileAsync(active, view.FbEnabled, () => active == token);
          } catch (Exception ex) {
            if (loaded && active == token) ipc.RecordError("LeaseSetting", ex);
          }
          if (!KeepSession(active)) return;
        }
        view.RefreshLastState(IsRunning, IsPinned);
      };

      view.DiagButton.Click += async (s, ev) => {
        try {
          await ipc.ExportDiagnosticsAsync();
          view.SetBadgeText("诊断已导出至 stereo-diag.txt");
        } catch (Exception ex) {
          ipc.RecordError("ExportDiag", ex);
          view.SetBadgeText("诊断导出失败");
        }
      };

      view.ToggleButton.Click += Switch;
      renderTimer.Tick += OnRenderTick;
      Loaded += (s, e) => {
        if (loaded) return;
        loaded = true;
        ownerWindow = Window.Current;
        ownerWindow.Activated += WindowActivated;
        ownerWindow.Closed += WindowClosed;
        view.PreviewUntilMs = StereoIpcClient.UtcNowMs() + 2600;
        SyncPinnedMode();
        view.RenderState("立体声方向", widget == null ? "点开始测试音量 · Win+G 可固定" : "点击开始 · 可用图钉固定", 0, 0, 0, false, false, 0, 0, null, 0, null, false, IsPinned);
      };
      Unloaded += (s, e) => Detach();
    }

    void WindowClosed(object sender, CoreWindowEventArgs args) { Detach(); }

    void Detach() {
      if (!loaded) return;
      loaded = false;
      ownerWindow.Activated -= WindowActivated;
      ownerWindow.Closed -= WindowClosed;
      ownerWindow = null;
      Stop();
    }

    void StartRenderLoop() { renderTimer.Start(); }
    void StopRenderLoop() { renderTimer.Stop(); }

    void OnRenderTick(object sender, object args) {
      if (!loaded || !IsRunning) return;
      if (!KeepSession(token)) return;
      if (pollingToken == token) return;
      long elapsed = sessionClock.ElapsedMilliseconds;
      bool pinnedChanged = IsPinned != lastPinned;
      bool dueLease = elapsed >= nextLease;
      bool needFade = (!view.LastSignal || !view.LastHadResolved) && view.HasActiveMarkers;

      if (ipc.ShmReady) {
        int tSeq = ipc.PeekTelemetrySeq();
        int fSeq = view.FbEnabled ? ipc.PeekMultiFbSeq() : 0;
        int s2Seq = view.FbEnabled ? ipc.PeekSingleFbSeq() : 0;
        bool seqChanged = tSeq != lastTelemSeq || fSeq != lastMultiFbSeq || s2Seq != lastSingleFbSeq;
        bool dueWatchdog = elapsed - lastPollElapsed >= 50;
        if (!seqChanged && !needFade && !dueLease && !dueWatchdog && !pinnedChanged) return;
        lastTelemSeq = tSeq;
        lastMultiFbSeq = fSeq;
        lastSingleFbSeq = s2Seq;
      } else if (!dueLease && elapsed - lastPollElapsed < 33 && !pinnedChanged) {
        return;
      }
      lastPollElapsed = elapsed;
      Tick();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e) {
      base.OnNavigatedTo(e);
      widget = e.Parameter as XboxGameBarWidget;
      if (widget != null) widget.GameBarDisplayModeChanged += ModeChanged;
      if (widget == null) {
        // Opaque standalone window. No capture starts on activation.
        Background = new SolidColorBrush(Color.FromArgb(255, 11, 20, 32));
        view.Root.MaxWidth = view.Root.MaxHeight = 600;
      }
      SyncPinnedMode();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e) {
      Detach();
      if (widget != null) widget.GameBarDisplayModeChanged -= ModeChanged;
      widget = null;
      base.OnNavigatedFrom(e);
    }

    async void ModeChanged(XboxGameBarWidget sender, object args) {
      if (Dispatcher.HasThreadAccess) SyncPinnedMode();
      else await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, SyncPinnedMode);
    }

    // The render timer is stopped until Start. Recheck mode when the overlay
    // regains focus, even if the host missed the mode-change notification.
    void WindowActivated(object sender, WindowActivatedEventArgs args) {
      if (loaded) SyncPinnedMode();
    }

    internal void SyncPinnedMode() {
      bool pinned = IsPinned;
      lastPinned = pinned;
      view.ApplyPinnedMode(pinned);
    }

    static double LoadHaloAlpha() {
      try {
        object v;
        if (ApplicationData.Current.LocalSettings.Values.TryGetValue("HaloOpacity", out v) && v is double) {
          return Math.Max(0.25, Math.Min(0.95, (double)v));
        }
      } catch (Exception) { }
      return 0.60;
    }

    static void SaveHaloAlpha(double alpha) {
      try { ApplicationData.Current.LocalSettings.Values["HaloOpacity"] = alpha; } catch (Exception) { }
    }

    static bool LoadFbSetting() {
      try {
        object v;
        if (ApplicationData.Current.LocalSettings.Values.TryGetValue("Fb8Enabled", out v) && v is bool) {
          return (bool)v;
        }
      } catch (Exception) { }
      return true;
    }

    static void SaveFbSetting(bool enabled) {
      try { ApplicationData.Current.LocalSettings.Values["Fb8Enabled"] = enabled; } catch (Exception) { }
    }

    static RadarColorTheme LoadColorTheme() {
      try {
        object v;
        if (ApplicationData.Current.LocalSettings.Values.TryGetValue("ColorTheme", out v) && v is int) {
          int idx = (int)v;
          if (idx >= 0 && idx <= 2) return (RadarColorTheme)idx;
        }
      } catch (Exception) { }
      return RadarColorTheme.ClassicRed;
    }

    static void SaveColorTheme(RadarColorTheme theme) {
      try { ApplicationData.Current.LocalSettings.Values["ColorTheme"] = (int)theme; } catch (Exception) { }
    }

    void ResetIndicators() {
      bearingBridge.Clear();
      weakSide.Clear();
      view.PanSmooth = 0;
      view.HideAllMarkers();
    }

    bool KeepSession(string active) {
      if (!loaded || active != token) return false;
      if (ipc.CurrentLease(active)) return true;
      Stop();
      RenderDisconnected("当前会话已结束", "");
      return false;
    }

    void Stop() {
      string prior = token;
      token = "";
      starting = false;
      StopRenderLoop();
      view.ToggleButton.Content = "开始";
      sessionClock.Reset();
      lastPollElapsed = 0;
      lastTelemSeq = lastSingleFbSeq = lastMultiFbSeq = 0;
      view.PreviewUntilMs = 0;
      ResetIndicators();
      if (prior.Length != 0) ipc.WriteShmLease(prior, false, false);
      ipc.CloseShm();
      if (prior.Length != 0) _ = ipc.DeleteLeaseFileIfOwnedAsync(prior);
    }

    async void Switch(object s, RoutedEventArgs e) {
      if (!loaded) return;
      if (IsRunning) {
        Stop();
        view.RenderState("立体声方向", "已停止 · 点击开始", 0, 0, 0, false, false, 0, 0, null, 0, null, false, IsPinned);
        return;
      }
      string active = token = Guid.NewGuid().ToString("N");
      view.ToggleButton.Content = "停止";
      try {
        starting = true;
        ipc.ResetSessionStats();
        sessionClock.Restart();
        lastUpdate = 0;
        lastPollElapsed = 0;
        lastTelemSeq = lastSingleFbSeq = lastMultiFbSeq = 0;
        nextLease = 1000;
        currentStream = 0;
        view.PreviewUntilMs = 0;
        ResetIndicators();
        view.RenderState("正在连接…", "多源内存通道", 0, 0, 0, false, false, 0, 0, null, 0, null, true, IsPinned);
        while (!ipc.WriteShmLease(active, true, view.FbEnabled, true)) {
          if (!ipc.IsOwner(active) || sessionClock.ElapsedMilliseconds >= 2000) {
            Stop();
            RenderDisconnected("会话忙，请重试", "");
            return;
          }
          await Task.Delay(15);
          if (!loaded || active != token) return;
        }
        await ipc.WriteLeaseFileAsync(active, view.FbEnabled, () => active == token);
        if (!KeepSession(active)) return;
        await FullTrustProcessLauncher.LaunchFullTrustProcessForCurrentAppAsync();
        if (KeepSession(active)) StartRenderLoop();
      } catch (Exception ex) {
        if (!KeepSession(active)) return;
        ipc.RecordError("Switch", ex);
        Stop();
        view.RenderState("无法启动声音分析", "", 0, 0, 0, false, false, 0, 0, null, 0, null, false, IsPinned);
      }
    }

    string DescribeMultiSources(int count, TrackRecord[] tracks, int fbCount, TrackFbRecord[] fbs, double panFallback, int singleFb, bool selfFire) {
      if (view.FbEnabled) {
        if (selfFire && count <= 0) return "居中强声抑制";
        int resolved = 0;
        int firstIdx = -1, firstFb = 0;
        double firstBearing = 0.0;
        for (int i = 0; i < count; i++) {
          for (int j = 0; j < fbCount; j++) {
            if (fbs[j].TrackId == tracks[i].TrackId && MarkerLayout.ValidBearing(fbs[j].FbCode, fbs[j].AlphaRelDeg)) {
              if (resolved == 0) { firstIdx = i; firstFb = fbs[j].FbCode; firstBearing = fbs[j].AlphaRelDeg; }
              resolved++;
              break;
            }
          }
        }
        if (resolved == 1 && firstIdx >= 0) {
          string dir = MarkerLayout.Direction(firstFb, firstBearing, tracks[firstIdx].ULat, true);
          string cueText = tracks[firstIdx].CueKind == StereoIpcProtocol.CueGunshot ? " · 强脉冲"
            : (tracks[firstIdx].CueKind == StereoIpcProtocol.CueSustained ? " · 持续" : " · 瞬态");
          return dir + cueText;
        }
        if (resolved >= 2) return string.Format(Ci, "{0} 路 360° 定位", resolved);
        if (singleFb == 1) return "正前方";
        if (singleFb == 2) return "正后方";
        return selfFire ? "居中强声抑制" : "等待 360° 定位";
      }
      if (count <= 0) {
        if (selfFire) return "居中强声抑制";
        string dir = panFallback < -0.13 ? "偏左" : panFallback > 0.13 ? "偏右" : "居中";
        return dir;
      }
      if (count == 1) {
        string dir = MarkerLayout.Direction(0, 0, tracks[0].ULat, false);
        string cueText = tracks[0].CueKind == StereoIpcProtocol.CueGunshot ? " · 强脉冲"
          : (tracks[0].CueKind == StereoIpcProtocol.CueSustained ? " · 持续" : " · 瞬态");
        return dir + cueText;
      }
      int nL = 0, nR = 0;
      for (int i = 0; i < count; i++) {
        if (tracks[i].ULat < 0) nL++; else nR++;
      }
      if (nL > 0 && nR > 0) return string.Format(Ci, "{0} 路声源 · 左{1} / 右{2}", count, nL, nR);
      if (nL > 0) return string.Format(Ci, "{0} 路声源 · 左侧×{1}", count, nL);
      return string.Format(Ci, "{0} 路声源 · 右侧×{1}", count, nR);
    }

    void RenderDisconnected(string text, string badge) {
      ResetIndicators();
      view.RenderState(text, badge, 0, 0, 0, false, false, 0, 0, null, 0, null, IsRunning, IsPinned);
    }

    void RenderTelemetry(string activeToken, long now, int stateCode, int flags, double l, double r, double p) {
      starting = false;
      lastUpdate = sessionClock.ElapsedMilliseconds;
      if (stateCode != StereoIpcProtocol.StateQuiet && stateCode != StereoIpcProtocol.StateLive) {
        RenderDisconnected(StereoStatus.Message(stateCode), "自动重连中");
        return;
      }
      if (StereoStatus.NewStream(flags, ref currentStream)) ResetIndicators();

      bool fbOn = view.FbEnabled;
      if (!fbOn && stateCode == StereoIpcProtocol.StateQuiet) {
        view.PanSmooth = 0;
        view.RenderState("无明显声音", "仅左右", 0, 0, 0, false, false, 0, 0, null, 0, null, true, IsPinned);
        return;
      }

      bool selfFire = (flags & StereoIpcProtocol.FlagSelfFire) != 0;
      bool hrtfCore = (flags & StereoIpcProtocol.FlagHrtfCore) != 0;
      bool discreteSurround = fbOn && (flags & StereoIpcProtocol.FlagDiscreteSurround) != 0;

      bool mmLockedSingle = false, mmLockedMulti = false;
      double singleBearing, listenerYaw = 0.0, nativeConfidence = 0.0;
      bool readDesktop = fbOn && !discreteSurround && StereoIpcProtocol.DesktopTrackingEnabled;
      int fbSingle = discreteSurround
        ? ipc.NativeBearing(out singleBearing, out nativeConfidence)
        : ipc.ReadDecoupledFrontBack(readDesktop, now, out mmLockedSingle, out singleBearing);
      int fbMultiCount = readDesktop ? ipc.TryReadShmMultiFb(true, now, out mmLockedMulti, out listenerYaw, tmpTrackFbs) : 0;
      bool mmLocked = mmLockedMulti || mmLockedSingle;

      int trackCount = 0;
      bool multiSelfFire = false;
      long trackMs;
      bool hasMulti = ipc.TryReadShmMultiTrack(activeToken, now, out trackCount, out multiSelfFire, out trackMs, tmpTracks);

      int live = 0;
      for (int i = 0; i < trackCount; i++) {
        if (tmpTracks[i].Rms > 0.0) tmpTracks[live++] = tmpTracks[i];
      }
      bool tailOnly = hasMulti && trackCount > 0 && live == 0;
      trackCount = live;
      bool effSelfFire = selfFire || multiSelfFire;

      // Native discrete 5.1/7.1 Gerzon 360 bearing applies directly to a single track or centered signal.
      if (discreteSurround && !effSelfFire && fbSingle != 0 && trackCount == 1) {
        tmpTrackFbs[0].TrackId = tmpTracks[0].TrackId;
        tmpTrackFbs[0].FbCode = fbSingle;
        tmpTrackFbs[0].AlphaRelDeg = singleBearing;
        tmpTrackFbs[0].Confidence = nativeConfidence;
        tmpTrackFbs[0].AudioMs = trackMs;
        tmpTrackFbs[0].Acoustic = false;
        tmpTrackFbs[0].Pulse = false;
        fbMultiCount = 1;
      }

      bool bridged = false;
      bool isolated = fbOn && !discreteSurround && mmLockedMulti && !effSelfFire && live == 1
        && fbMultiCount == 1 && tmpTracks[0].TrackId == tmpTrackFbs[0].TrackId
        && now - trackMs >= -50 && now - trackMs <= 120 && now - tmpTrackFbs[0].AudioMs <= 150;
      if (!isolated) bearingBridge.Clear();

      if (!discreteSurround) {
        for (int j = 0; j < fbMultiCount; j++) {
          var f = tmpTrackFbs[j];
          bool valid = false;
          for (int i = 0; i < live; i++) {
            if (tmpTracks[i].TrackId != f.TrackId) continue;
            valid = MarkerLayout.Current(trackMs, f.AudioMs, tmpTracks[i].ULat, f.FbCode, f.AlphaRelDeg);
            break;
          }
          if (!valid || (effSelfFire && (f.Acoustic || f.Pulse || f.MultiSafe))
              || ((f.Acoustic || f.Pulse) && !f.MultiSafe && live != 1)) {
            tmpTrackFbs[j].FbCode = 0;
          }
          if (isolated) {
            if (f.FbCode != 0 && !valid) bearingBridge.Clear();
            else bridged = bearingBridge.Update(f.TrackId, trackMs, f.AudioMs,
              tmpTracks[0].ULat, listenerYaw, ref tmpTrackFbs[j].FbCode, ref tmpTrackFbs[j].AlphaRelDeg);
          }
        }
      }

      if (effSelfFire || stateCode != StereoIpcProtocol.StateLive || (!discreteSurround && (trackCount > 0 || Math.Abs(p) > 0.25)) || (discreteSurround && trackCount > 1)) {
        fbSingle = 0;
      }

      bool pending = weakSide.Pending(
        fbOn && !discreteSurround && hasMulti && live == 1 && stateCode == StereoIpcProtocol.StateLive && !effSelfFire
          && (fbMultiCount == 0 || (fbMultiCount == 1 && tmpTrackFbs[0].FbCode == 0)),
        tmpTracks[0].TrackId, trackMs, tmpTracks[0].ULat, p, l, r);
      if (pending) {
        trackCount = fbMultiCount = 0;
        tailOnly = true;
        p = 0;
      }
      if (fbOn && trackCount == 0 && fbSingle == 0 && Math.Abs(p) <= 0.13) view.PanSmooth = 0;

      string mmTag = !fbOn ? "仅左右" : (discreteSurround ? "原生环绕" : (mmLocked ? "仅 360° 展示" : (StereoIpcProtocol.DesktopTrackingEnabled ? "待锁小地图" : "仅左右 · 等待离散环绕声")));
      if (stateCode == StereoIpcProtocol.StateLive || (hasMulti && trackCount > 0)) {
        string title = DescribeMultiSources(hasMulti ? trackCount : 0, tmpTracks, fbMultiCount, tmpTrackFbs, p, fbSingle, effSelfFire);
        if (fbSingle != 0) mmTag = discreteSurround ? "原生环绕 · 360°" : "360° 已定位";
        if (!discreteSurround) {
          int resolvedMulti = 0;
          for (int i = 0; i < trackCount; i++) {
            for (int j = 0; j < fbMultiCount; j++) {
              if (tmpTrackFbs[j].TrackId == tmpTracks[i].TrackId && tmpTrackFbs[j].FbCode != 0) {
                resolvedMulti++;
                mmTag = tmpTrackFbs[j].Pulse ? "重复声定位"
                  : (tmpTrackFbs[j].MultiSafe && trackCount >= 2 ? "多源 360°"
                    : (tmpTrackFbs[j].Acoustic ? "双耳估向" : "360° 追踪"));
              }
            }
          }
          if (resolvedMulti >= 2) mmTag = "多源 360°";
        }
        if (bridged) mmTag = "短时保持";
        string modeTag = effSelfFire ? (trackCount > 0 ? "居中抑制+侧向" : "无侧向提示") : (trackCount >= 2 ? "多源分解" : (hrtfCore ? "HRTF" : "方向标"));
        view.RenderState(
          title, modeTag + " · " + mmTag, l, r, p, true, effSelfFire, fbSingle,
          hasMulti ? trackCount : 0,
          (trackCount > 0 || (tailOnly && fbSingle == 0)) ? tmpTracks : null,
          fbMultiCount, tmpTrackFbs, true, IsPinned, singleBearing, listenerYaw, mmLockedMulti);
      } else {
        view.RenderState("无明显声音", mmTag, 0, 0, 0, false, false, 0, 0, null, 0, null, true, IsPinned, 0.0, listenerYaw, mmLockedMulti);
      }
    }

    Task NoUpdateAsync(string active) {
      if (!loaded || active != token) return Task.CompletedTask;
      if (sessionClock.ElapsedMilliseconds - lastUpdate > 9000) {
        string message = starting ? "未连接，请重试" : "连接中断，请重试";
        Stop();
        if (loaded && !IsRunning) RenderDisconnected(message, "");
      } else if (!starting) {
        RenderDisconnected("等待声音更新", "");
      }
      return Task.CompletedTask;
    }

    async void Tick() {
      if (!loaded || !IsRunning || pollingToken == token) return;
      string active = token;
      pollingToken = active;
      try {
        if (IsPinned != lastPinned) SyncPinnedMode();
        long elapsed = sessionClock.ElapsedMilliseconds;
        lastPollElapsed = elapsed;
        bool renew = elapsed >= nextLease;
        if (renew) {
          if (!ipc.WriteShmLease(active, true, view.FbEnabled)) { Stop(); return; }
          nextLease = elapsed + 1000;
        }
        long now = StereoIpcClient.UtcNowMs();
        ipc.RecordTickGap(now);

        long at; int sc, fl; double l, r, p;
        bool mapped = ipc.TryReadShmTelemetry(active, out at, out sc, out fl, out l, out r, out p);
        if (mapped && ipc.TryAcceptFrame(active, now, at, sc, fl, false, l, r, p)) {
          RenderTelemetry(active, now, sc, fl, l, r, p);
          return;
        }

        long previous = mapped && at <= now + 100 ? at : 0;
        if (renew) await ipc.WriteLeaseFileAsync(active, view.FbEnabled, () => active == token);
        if (!KeepSession(active)) return;
        Tuple<bool, long, int, int, double, double, double> fallback = null;
        try {
          fallback = await ipc.TryReadTextFallbackAsync(active, previous);
        } catch (Exception ex) {
          if (!KeepSession(active)) return;
          // A file failure does not invalidate a concurrent shared publication.
          ipc.RecordError("ReadTextFallback", ex);
        }
        if (!KeepSession(active)) return;
        // A new stream or error can arrive during the awaited file read.
        // Refresh the same session before committing any fallback or disconnect.
        mapped = ipc.TryReadShmTelemetry(active, out at, out sc, out fl, out l, out r, out p);
        now = StereoIpcClient.UtcNowMs();
        if (mapped && ipc.TryAcceptFrame(active, now, at, sc, fl, false, l, r, p)) {
          RenderTelemetry(active, now, sc, fl, l, r, p);
          return;
        }
        if (mapped && at <= now + 100) previous = Math.Max(previous, at);
        if (fallback != null && fallback.Item1 && fallback.Item2 > previous &&
            ipc.TryAcceptFrame(active, now, fallback.Item2, fallback.Item3, fallback.Item4,
              true, fallback.Item5, fallback.Item6, fallback.Item7)) {
          RenderTelemetry(active, now, fallback.Item3, fallback.Item4, fallback.Item5, fallback.Item6, fallback.Item7);
          return;
        }
        await NoUpdateAsync(active);
      } catch (Exception ex) {
        if (!KeepSession(active)) return;
        ipc.RecordError("Tick", ex);
        await NoUpdateAsync(active);
      } finally {
        if (pollingToken == active) pollingToken = null;
      }
    }
  }
}
