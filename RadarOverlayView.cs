using System;
using System.Globalization;
using FairyStereo.Ipc;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;

namespace FairyStereoWidget {
  internal enum RadarColorTheme {
    ClassicRed = 0,
    ColorblindBlueOrange = 1,
    HighContrast = 2
  }

  // Owns the XAML hollow-halo radar canvas, directional marker slots, and unpinned setup panel.
  internal sealed class RadarOverlayView {
    const double CanvasSize = 402.0;
    const double Center = 201.0;
    const double MinimapBezelR = 186.7;
    const double HaloR = 195.2;
    const int MaxTracks = StereoIpcProtocol.MaxTracks;

    static readonly CultureInfo Ci = CultureInfo.InvariantCulture;
    static SolidColorBrush MakeBrush(byte a, byte r, byte g, byte b) { return new SolidColorBrush(Color.FromArgb(a, r, g, b)); }
    static double Clamp(double v, double min, double max) { return Math.Max(min, Math.Min(max, v)); }
    static double Meter(double v) { return v <= 0 ? 0 : Clamp((20 * Math.Log10(v) + 56) * 100 / 56, 0, 100); }

    sealed class PaletteSpec {
      public string ButtonLabel;
      public SolidColorBrush Footstep;
      public SolidColorBrush Sustained;
      public SolidColorBrush Gunshot;
      public SolidColorBrush BackAlert;
      public SolidColorBrush FrontAlert;
      public SolidColorBrush StrokeHi;
      public SolidColorBrush GunshotStrokeHi;
      public SolidColorBrush ArcSoft;
      public SolidColorBrush SelfFire;
      public SolidColorBrush BaseRing;
      public SolidColorBrush Ticks;
      public SolidColorBrush AlignDash;
      public SolidColorBrush PanelBorder;
      public SolidColorBrush BadgeText;
      public double BaseStrokeWidth;
      public double ChevronStrokeWidth;
      public double GunshotStrokeWidth;
      public double PinnedTrackScale;
    }

    static PaletteSpec[] CreatePalettes() {
      return new PaletteSpec[] {
      // 0: Classic high-visibility red (default, 1.4.2.3 parity)
      new PaletteSpec {
        ButtonLabel = "配色: 经典红",
        Footstep = MakeBrush(255, 255, 50, 44),
        Sustained = MakeBrush(255, 255, 114, 42),
        Gunshot = MakeBrush(255, 255, 28, 62),
        BackAlert = MakeBrush(255, 255, 22, 68),
        FrontAlert = MakeBrush(255, 255, 68, 38),
        StrokeHi = MakeBrush(245, 255, 200, 192),
        GunshotStrokeHi = MakeBrush(250, 255, 232, 148),
        ArcSoft = MakeBrush(255, 255, 76, 66),
        SelfFire = MakeBrush(255, 255, 184, 77),
        BaseRing = MakeBrush(255, 165, 190, 210),
        Ticks = MakeBrush(255, 200, 218, 232),
        AlignDash = MakeBrush(215, 255, 92, 82),
        PanelBorder = MakeBrush(155, 255, 78, 68),
        BadgeText = MakeBrush(220, 255, 185, 180),
        BaseStrokeWidth = 2.0,
        ChevronStrokeWidth = 1.1,
        GunshotStrokeWidth = 1.6,
        PinnedTrackScale = 0.42
      },
      // 1: Okabe-Ito / Paul Tol CVD-safe Blue (front/lateral) vs Vermilion-Orange (rear danger)
      new PaletteSpec {
        ButtonLabel = "配色: 色盲蓝橙",
        Footstep = MakeBrush(255, 0, 168, 255),
        Sustained = MakeBrush(255, 34, 211, 238),
        Gunshot = MakeBrush(255, 96, 239, 255),
        BackAlert = MakeBrush(255, 255, 140, 0),
        FrontAlert = MakeBrush(255, 56, 189, 248),
        StrokeHi = MakeBrush(248, 248, 252, 255),
        GunshotStrokeHi = MakeBrush(255, 255, 247, 204),
        ArcSoft = MakeBrush(255, 86, 204, 242),
        SelfFire = MakeBrush(255, 192, 132, 252),
        BaseRing = MakeBrush(255, 180, 212, 236),
        Ticks = MakeBrush(255, 212, 232, 248),
        AlignDash = MakeBrush(220, 56, 189, 248),
        PanelBorder = MakeBrush(175, 56, 189, 248),
        BadgeText = MakeBrush(230, 186, 230, 253),
        BaseStrokeWidth = 2.0,
        ChevronStrokeWidth = 1.3,
        GunshotStrokeWidth = 1.8,
        PinnedTrackScale = 0.46
      },
      // 2: WCAG AAA High Contrast (vivid Cyan front + pure Yellow rear with dark halo outline)
      new PaletteSpec {
        ButtonLabel = "配色: 高对比",
        Footstep = MakeBrush(255, 0, 245, 255),
        Sustained = MakeBrush(255, 255, 255, 255),
        Gunshot = MakeBrush(255, 255, 77, 255),
        BackAlert = MakeBrush(255, 255, 230, 0),
        FrontAlert = MakeBrush(255, 0, 245, 255),
        StrokeHi = MakeBrush(255, 10, 16, 24),
        GunshotStrokeHi = MakeBrush(255, 255, 255, 255),
        ArcSoft = MakeBrush(255, 0, 245, 255),
        SelfFire = MakeBrush(255, 255, 242, 117),
        BaseRing = MakeBrush(255, 238, 246, 255),
        Ticks = MakeBrush(255, 255, 255, 255),
        AlignDash = MakeBrush(240, 0, 245, 255),
        PanelBorder = MakeBrush(220, 0, 245, 255),
        BadgeText = MakeBrush(245, 224, 252, 255),
        BaseStrokeWidth = 2.4,
        ChevronStrokeWidth = 1.8,
        GunshotStrokeWidth = 2.0,
        PinnedTrackScale = 0.62
      }
      };
    }

    readonly PaletteSpec[] palettes;
    PaletteSpec palette;

    sealed class VisualMarkerSlot {
      public bool Active;
      public int TrackId;
      public int CueKind;
      public int FbCode;
      public double AngleDeg;
      public double Strength;
      public double Confidence;
      public double SpreadDeg;
      public double Visibility;
      public double HalfSpanDeg;
      public long LastLiveMs;

      public Windows.UI.Xaml.Shapes.Path ArcPath;
      public PathFigure ArcFig;
      public ArcSegment ArcSeg;
      public Polygon Chevron;
      public RotateTransform ChevronRot;
      public Polygon BackWingL;
      public RotateTransform BackWingLRot;
      public Polygon BackWingR;
      public RotateTransform BackWingRRot;
    }

    readonly SolidColorBrush transparent = MakeBrush(0, 0, 0, 0);
    readonly SolidColorBrush muted = MakeBrush(230, 195, 220, 240);
    readonly SolidColorBrush bgSetup = MakeBrush(155, 8, 16, 28);
    readonly SolidColorBrush pillBg = MakeBrush(230, 10, 18, 30);

    readonly Canvas radar = new Canvas { Width = CanvasSize, Height = CanvasSize };
    readonly Ellipse baseHaloTrack, centerHalo;
    readonly Line tickLeft, tickRight, tickBack;
    readonly Windows.UI.Xaml.Shapes.Path centerArcLeft, centerArcRight;
    readonly Polygon frontNotch, selfFireBar;
    readonly VisualMarkerSlot[] markers = new VisualMarkerSlot[MaxTracks];

    readonly Ellipse alignDashedCircle;
    readonly Line alignCrossH, alignCrossV;
    readonly Border alignHintPill, controlPanel;
    readonly TextBlock hintText;
    bool lastRunning;
    const string SetupHint = "▲ 正上方=前方 · 多源 360° 空间声场 · 对齐后点置顶";
    const string IdleHint = "立体声方向未启动 · 按 Win+G 后点开始";
    readonly TextBlock label = new TextBlock { FontSize = 15, FontWeight = Windows.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
    readonly TextBlock subBadge = new TextBlock { FontSize = 11, Foreground = MakeBrush(220, 255, 185, 180), HorizontalAlignment = HorizontalAlignment.Center };
    readonly ProgressBar leftBar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 5, Width = 74 };
    readonly ProgressBar rightBar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 5, Width = 74 };
    readonly TextBlock alphaLabel = new TextBlock { Text = "光环透明度 60%", FontSize = 11, Foreground = MakeBrush(225, 205, 232, 248), HorizontalAlignment = HorizontalAlignment.Center };

    readonly int[] layoutIds = new int[MaxTracks], layoutSides = new int[MaxTracks];
    readonly TrackRecord[] effTracks = new TrackRecord[MaxTracks];
    readonly int[] effFbs = new int[MaxTracks];
    readonly double[] effRelDeg = new double[MaxTracks];
    readonly double[] effConf = new double[MaxTracks];
    readonly double[] effSpread = new double[MaxTracks];
    readonly bool[] slotMatched = new bool[MaxTracks];
    bool hasPrevYaw;
    double prevYawDeg;

    public Grid Root { get; private set; }
    public Button ToggleButton { get; private set; }
    public Button FbToggleButton { get; private set; }
    public Slider AlphaSlider { get; private set; }
    public Button PaletteButton { get; private set; }
    public Button DiagButton { get; private set; }

    public double PanSmooth;
    public double HaloAlpha = 0.60;
    public bool FbEnabled = true;
    public RadarColorTheme ColorTheme { get; private set; }
    public long PreviewUntilMs;
    public bool LastSignal { get { return lastSignal; } }
    public bool LastHadResolved { get { return lastHadResolved; } }
    public bool HasActiveMarkers {
      get {
        for (int i = 0; i < MaxTracks; i++) if (markers[i].Active) return true;
        return false;
      }
    }

    string lastText = "纯 360° 空间雷达", lastBadge = "左贴屏边对齐";
    double lastL, lastR, lastPos;
    bool lastSignal, lastSelfFire, lastHadResolved;
    int lastTrackCount;

    public RadarOverlayView(double initialHaloAlpha, bool initialFbEnabled, RadarColorTheme initialTheme = RadarColorTheme.ClassicRed) {
      palettes = CreatePalettes();
      HaloAlpha = Clamp(initialHaloAlpha, 0.25, 0.95);
      FbEnabled = initialFbEnabled;
      int idx = (int)initialTheme;
      if (idx < 0 || idx >= palettes.Length) idx = 0;
      ColorTheme = (RadarColorTheme)idx;
      palette = palettes[idx];

      Root = new Grid { Background = bgSetup };
      ToggleButton = new Button { Content = "开始", Padding = new Thickness(16, 6, 16, 6), FontSize = 13 };
      FbToggleButton = new Button { Content = FbEnabled ? "360° 定位 开" : "360° 定位 关", Padding = new Thickness(10, 6, 10, 6), FontSize = 12 };
      AlphaSlider = new Slider { Minimum = 25, Maximum = 95, StepFrequency = 5, Value = Math.Round(HaloAlpha * 100.0), Width = 168, IsThumbToolTipEnabled = false };
      PaletteButton = new Button { Content = palette.ButtonLabel, Padding = new Thickness(8, 2, 8, 2), FontSize = 10, Opacity = 0.92 };
      DiagButton = new Button { Content = "导出诊断", Padding = new Thickness(8, 2, 8, 2), FontSize = 10, Opacity = 0.85 };

      baseHaloTrack = new Ellipse {
        Width = HaloR * 2.0, Height = HaloR * 2.0,
        Stroke = palette.BaseRing, StrokeThickness = palette.BaseStrokeWidth
      };
      Canvas.SetLeft(baseHaloTrack, Center - HaloR);
      Canvas.SetTop(baseHaloTrack, Center - HaloR);
      radar.Children.Add(baseHaloTrack);

      centerHalo = new Ellipse {
        Width = HaloR * 2.0, Height = HaloR * 2.0,
        Stroke = MakeBrush(255, 188, 216, 236), StrokeThickness = 4.0, Opacity = 0.0
      };
      Canvas.SetLeft(centerHalo, Center - HaloR);
      Canvas.SetTop(centerHalo, Center - HaloR);
      radar.Children.Add(centerHalo);

      tickLeft = new Line { X1 = Center - HaloR - 4.5, Y1 = Center, X2 = Center - HaloR + 2.5, Y2 = Center, Stroke = palette.Ticks, StrokeThickness = 1.8 };
      tickRight = new Line { X1 = Center + HaloR - 2.5, Y1 = Center, X2 = Center + HaloR + 4.5, Y2 = Center, Stroke = palette.Ticks, StrokeThickness = 1.8 };
      tickBack = new Line { X1 = Center, Y1 = Center + HaloR - 2.5, X2 = Center, Y2 = Center + HaloR + 4.5, Stroke = palette.Ticks, StrokeThickness = 1.8 };
      radar.Children.Add(tickLeft);
      radar.Children.Add(tickRight);
      radar.Children.Add(tickBack);

      centerArcLeft = BuildStaticArc(Center, Center, HaloR, 164, 196, palette.ArcSoft, 4.5);
      centerArcRight = BuildStaticArc(Center, Center, HaloR, -16, 16, palette.ArcSoft, 4.5);
      radar.Children.Add(centerArcLeft);
      radar.Children.Add(centerArcRight);

      for (int i = 0; i < MaxTracks; i++) markers[i] = CreateMarkerSlot();

      frontNotch = new Polygon {
        Fill = MakeBrush(255, 235, 245, 255),
        Points = new PointCollection {
          new Point(Center, Center - HaloR - 5.5),
          new Point(Center - 5.0, Center - HaloR + 1.8),
          new Point(Center + 5.0, Center - HaloR + 1.8)
        }
      };
      radar.Children.Add(frontNotch);

      selfFireBar = new Polygon {
        Fill = palette.SelfFire, Opacity = 0.0,
        Points = new PointCollection {
          new Point(Center - 12.0, Center - HaloR - 3.5),
          new Point(Center + 12.0, Center - HaloR - 3.5),
          new Point(Center + 9.0, Center - HaloR + 1.0),
          new Point(Center - 9.0, Center - HaloR + 1.0)
        }
      };
      radar.Children.Add(selfFireBar);

      alignDashedCircle = new Ellipse {
        Width = MinimapBezelR * 2.0, Height = MinimapBezelR * 2.0,
        Stroke = palette.AlignDash, StrokeThickness = 2.0,
        StrokeDashArray = new DoubleCollection { 6, 4 }
      };
      Canvas.SetLeft(alignDashedCircle, Center - MinimapBezelR);
      Canvas.SetTop(alignDashedCircle, Center - MinimapBezelR);
      radar.Children.Add(alignDashedCircle);

      alignCrossH = new Line { X1 = Center - 26, Y1 = Center, X2 = Center + 26, Y2 = Center, Stroke = MakeBrush(95, 255, 255, 255), StrokeThickness = 1 };
      alignCrossV = new Line { X1 = Center, Y1 = Center - 26, X2 = Center, Y2 = Center + 26, Stroke = MakeBrush(95, 255, 255, 255), StrokeThickness = 1 };
      radar.Children.Add(alignCrossH);
      radar.Children.Add(alignCrossV);

      hintText = new TextBlock {
        Text = SetupHint,
        FontSize = 11,
        Foreground = MakeBrush(245, 255, 232, 228),
        TextAlignment = TextAlignment.Center
      };
      alignHintPill = new Border {
        Background = pillBg, CornerRadius = new CornerRadius(10),
        Padding = new Thickness(10, 4, 10, 4), Child = hintText, Width = 286
      };
      Canvas.SetLeft(alignHintPill, Center - 143);
      Canvas.SetTop(alignHintPill, 28);
      radar.Children.Add(alignHintPill);

      var ctrlStack = new StackPanel { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
      label.Foreground = palette.ArcSoft;
      subBadge.Foreground = palette.BadgeText;
      ctrlStack.Children.Add(label);
      ctrlStack.Children.Add(subBadge);

      var meters = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center };
      leftBar.Foreground = palette.Footstep;
      rightBar.Foreground = palette.Footstep;
      var lBox = new StackPanel { Spacing = 2 };
      lBox.Children.Add(new TextBlock { Text = "L 左", FontSize = 10, Foreground = muted });
      lBox.Children.Add(leftBar);
      var rBox = new StackPanel { Spacing = 2 };
      rBox.Children.Add(new TextBlock { Text = "右 R", FontSize = 10, Foreground = muted, HorizontalAlignment = HorizontalAlignment.Right });
      rBox.Children.Add(rightBar);
      meters.Children.Add(lBox);
      meters.Children.Add(rBox);
      ctrlStack.Children.Add(meters);

      alphaLabel.Text = string.Format(Ci, "光环透明度 {0:F0}%", AlphaSlider.Value);
      var alphaBox = new StackPanel { Spacing = 0, HorizontalAlignment = HorizontalAlignment.Center };
      alphaBox.Children.Add(alphaLabel);
      alphaBox.Children.Add(AlphaSlider);
      ctrlStack.Children.Add(alphaBox);

      var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
      btnRow.Children.Add(ToggleButton);
      btnRow.Children.Add(FbToggleButton);
      ctrlStack.Children.Add(btnRow);

      var utilRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
      utilRow.Children.Add(PaletteButton);
      utilRow.Children.Add(DiagButton);
      ctrlStack.Children.Add(utilRow);

      controlPanel = new Border {
        Background = pillBg,
        BorderBrush = palette.PanelBorder,
        BorderThickness = new Thickness(1.2),
        CornerRadius = new CornerRadius(12),
        Padding = new Thickness(14, 10, 14, 8),
        Width = 224,
        Child = ctrlStack
      };
      Canvas.SetLeft(controlPanel, Center - 112);
      Canvas.SetTop(controlPanel, Center - 92);
      radar.Children.Add(controlPanel);

      Root.Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = radar });
    }

    public void SetColorTheme(RadarColorTheme theme) {
      int idx = (int)theme;
      if (idx < 0 || idx >= palettes.Length) idx = 0;
      ColorTheme = (RadarColorTheme)idx;
      palette = palettes[idx];
      PaletteButton.Content = palette.ButtonLabel;
      baseHaloTrack.Stroke = palette.BaseRing;
      baseHaloTrack.StrokeThickness = palette.BaseStrokeWidth;
      tickLeft.Stroke = tickRight.Stroke = tickBack.Stroke = palette.Ticks;
      centerArcLeft.Stroke = centerArcRight.Stroke = palette.ArcSoft;
      selfFireBar.Fill = palette.SelfFire;
      alignDashedCircle.Stroke = palette.AlignDash;
      controlPanel.BorderBrush = palette.PanelBorder;
      label.Foreground = palette.ArcSoft;
      subBadge.Foreground = palette.BadgeText;
      leftBar.Foreground = rightBar.Foreground = palette.Footstep;
      for (int i = 0; i < MaxTracks; i++) {
        markers[i].BackWingL.Fill = palette.BackAlert;
        markers[i].BackWingR.Fill = palette.BackAlert;
        markers[i].BackWingL.Stroke = palette.StrokeHi;
        markers[i].BackWingR.Stroke = palette.StrokeHi;
        if (markers[i].Active) ApplyMarkerVisual(markers[i], HaloAlpha);
      }
    }

    static Windows.UI.Xaml.Shapes.Path BuildStaticArc(double cx, double cy, double r, double startDeg, double endDeg, SolidColorBrush stroke, double thickness) {
      double sRad = startDeg * Math.PI / 180.0;
      double eRad = endDeg * Math.PI / 180.0;
      var seg = new ArcSegment {
        Point = new Point(cx + r * Math.Cos(eRad), cy + r * Math.Sin(eRad)),
        Size = new Size(r, r),
        IsLargeArc = Math.Abs(endDeg - startDeg) > 180.0,
        SweepDirection = SweepDirection.Clockwise
      };
      var fig = new PathFigure { StartPoint = new Point(cx + r * Math.Cos(sRad), cy + r * Math.Sin(sRad)), IsClosed = false };
      fig.Segments.Add(seg);
      var geo = new PathGeometry();
      geo.Figures.Add(fig);
      return new Windows.UI.Xaml.Shapes.Path {
        Data = geo, Stroke = stroke, StrokeThickness = thickness,
        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Opacity = 0.0
      };
    }

    static void UpdateArcGeometry(PathFigure fig, ArcSegment seg, double centerAngleDeg, double halfSpanDeg) {
      double span = Clamp(halfSpanDeg, 6.0, 42.0);
      double sRad = (centerAngleDeg - span) * Math.PI / 180.0;
      double eRad = (centerAngleDeg + span) * Math.PI / 180.0;
      fig.StartPoint = new Point(Center + HaloR * Math.Cos(sRad), Center + HaloR * Math.Sin(sRad));
      seg.Point = new Point(Center + HaloR * Math.Cos(eRad), Center + HaloR * Math.Sin(eRad));
      seg.IsLargeArc = (2.0 * span) > 180.0;
    }

    Polygon BuildMainChevron(out RotateTransform rot) {
      rot = new RotateTransform { CenterX = Center, CenterY = Center, Angle = 0.0 };
      return new Polygon {
        Fill = palette.Footstep, Stroke = palette.StrokeHi, StrokeThickness = palette.ChevronStrokeWidth,
        StrokeLineJoin = PenLineJoin.Round, Opacity = 0.0, RenderTransform = rot,
        Points = new PointCollection {
          new Point(Center, Center - 200.8),
          new Point(Center + 11.5, Center - 192.3),
          new Point(Center, Center - 195.2),
          new Point(Center - 11.5, Center - 192.3)
        }
      };
    }

    Polygon BuildBackWing(double sideSign, out RotateTransform rot) {
      rot = new RotateTransform { CenterX = Center, CenterY = Center, Angle = 0.0 };
      return new Polygon {
        Fill = palette.BackAlert, Stroke = palette.StrokeHi, StrokeThickness = 0.8,
        StrokeLineJoin = PenLineJoin.Round, Opacity = 0.0, RenderTransform = rot,
        Points = new PointCollection {
          new Point(Center + sideSign * 15.0, Center - 199.4),
          new Point(Center + sideSign * 22.0, Center - 192.6),
          new Point(Center + sideSign * 13.0, Center - 193.6)
        }
      };
    }

    VisualMarkerSlot CreateMarkerSlot() {
      var seg = new ArcSegment { Point = new Point(Center + HaloR, Center), Size = new Size(HaloR, HaloR), IsLargeArc = false, SweepDirection = SweepDirection.Clockwise };
      var fig = new PathFigure { StartPoint = new Point(Center, Center - HaloR), IsClosed = false };
      fig.Segments.Add(seg);
      var geo = new PathGeometry();
      geo.Figures.Add(fig);
      var path = new Windows.UI.Xaml.Shapes.Path {
        Data = geo, Stroke = palette.Footstep, StrokeThickness = 5.8,
        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Opacity = 0.0
      };
      RotateTransform cRot, wLRot, wRRot;
      var chev = BuildMainChevron(out cRot);
      var wingL = BuildBackWing(-1.0, out wLRot);
      var wingR = BuildBackWing(1.0, out wRRot);
      radar.Children.Add(path);
      radar.Children.Add(wingL);
      radar.Children.Add(wingR);
      radar.Children.Add(chev);
      return new VisualMarkerSlot {
        ArcPath = path, ArcFig = fig, ArcSeg = seg,
        Chevron = chev, ChevronRot = cRot,
        BackWingL = wingL, BackWingLRot = wLRot,
        BackWingR = wingR, BackWingRRot = wRRot
      };
    }

    public void UpdateAlphaLabel(double percent) {
      alphaLabel.Text = string.Format(Ci, "光环透明度 {0:F0}%", Math.Round(percent));
    }

    readonly System.Diagnostics.Stopwatch badgeClock = new System.Diagnostics.Stopwatch();

    public void SetBadgeText(string badge) {
      badgeClock.Restart();
      subBadge.Text = badge;
      subBadge.Visibility = string.IsNullOrEmpty(badge) ? Visibility.Collapsed : Visibility.Visible;
    }

    public void HideAllMarkers() {
      for (int i = 0; i < MaxTracks; i++) {
        var m = markers[i];
        m.Active = false;
        m.Visibility = 0.0;
        m.ArcPath.Opacity = 0.0;
        m.Chevron.Opacity = 0.0;
        m.BackWingL.Opacity = 0.0;
        m.BackWingR.Opacity = 0.0;
      }
      centerArcLeft.Opacity = 0.0;
      centerArcRight.Opacity = centerHalo.Opacity = 0.0;
      selfFireBar.Opacity = 0.0;
    }

    void ApplyMarkerVisual(VisualMarkerSlot m, double alphaScale) {
      bool sector = MarkerLayout.SideSector(FbEnabled, m.FbCode);
      if (!m.Active || m.Visibility < 0.04 || sector) {
        m.ArcPath.Opacity = 0.0;
        m.Chevron.Opacity = 0.0;
        m.BackWingL.Opacity = 0.0;
        m.BackWingR.Opacity = 0.0;
        return;
      }
      double rotAngle = m.AngleDeg + 90.0;
      UpdateArcGeometry(m.ArcFig, m.ArcSeg, m.AngleDeg, m.HalfSpanDeg);
      m.ChevronRot.Angle = rotAngle;
      m.BackWingLRot.Angle = rotAngle;
      m.BackWingRRot.Angle = rotAngle;

      SolidColorBrush fill = m.FbCode == 2
        ? palette.BackAlert
        : (m.CueKind == StereoIpcProtocol.CueGunshot
          ? palette.Gunshot
          : (m.FbCode == 1 ? palette.FrontAlert : (m.CueKind == StereoIpcProtocol.CueSustained ? palette.Sustained : palette.Footstep)));
      bool gunshot = m.CueKind == StereoIpcProtocol.CueGunshot;
      m.ArcPath.Stroke = fill;
      m.ArcPath.StrokeThickness = m.FbCode == 2 ? 7.2 : (gunshot ? 6.8 : (m.CueKind == StereoIpcProtocol.CueFootstep ? 6.0 : 5.2));
      m.Chevron.Fill = fill;
      m.Chevron.Stroke = gunshot ? palette.GunshotStrokeHi : palette.StrokeHi;
      m.Chevron.StrokeThickness = gunshot ? palette.GunshotStrokeWidth : palette.ChevronStrokeWidth;
      m.BackWingL.Fill = palette.BackAlert;
      m.BackWingR.Fill = palette.BackAlert;
      m.BackWingL.Stroke = palette.StrokeHi;
      m.BackWingR.Stroke = palette.StrokeHi;

      double confScale = (m.FbCode != 0 && m.Confidence > 0.0) ? Clamp(0.58 + 0.42 * m.Confidence, 0.58, 1.0) : 1.0;
      double opArc = Clamp(m.Visibility * (0.48 + 0.52 * m.Strength) * alphaScale * 0.92, 0.0, 0.96);
      double opChev = Clamp(m.Visibility * (0.65 + 0.35 * m.Strength) * confScale * alphaScale * 1.15, 0.0, 1.0);
      m.ArcPath.Opacity = opArc;
      m.Chevron.Opacity = opChev;
      double wingOp = (m.FbCode == 2) ? Clamp(opChev * 0.92, 0.0, 0.96) : 0.0;
      m.BackWingL.Opacity = wingOp;
      m.BackWingR.Opacity = wingOp;
    }

    void UpdateHint(bool pinned) {
      hintText.Text = pinned ? IdleHint : SetupHint;
      alignHintPill.Visibility = pinned && lastRunning ? Visibility.Collapsed : Visibility.Visible;
    }

    public void ApplyPinnedMode(bool pinned) {
      Visibility setupVis = pinned ? Visibility.Collapsed : Visibility.Visible;
      alignDashedCircle.Visibility = setupVis;
      alignCrossH.Visibility = setupVis;
      alignCrossV.Visibility = setupVis;
      UpdateHint(pinned);
      controlPanel.Visibility = setupVis;
      Root.Background = pinned ? transparent : bgSetup;

      double trackOp = pinned ? Clamp(HaloAlpha * palette.PinnedTrackScale, 0.20, 0.72) : 0.85;
      double tickOp = pinned ? Clamp(HaloAlpha * 0.58, 0.26, 0.60) : 0.88;
      baseHaloTrack.Opacity = trackOp;
      tickLeft.Opacity = tickOp;
      tickRight.Opacity = tickOp;
      tickBack.Opacity = tickOp;
      frontNotch.Opacity = pinned ? Clamp(HaloAlpha * 0.85, 0.38, 0.82) : 0.95;

      if (pinned) {
        PreviewUntilMs = 0;
        if (!lastSignal && lastTrackCount == 0) HideAllMarkers();
      }
    }

    void ShowMultiPreview() {
      double[] angles = new double[] { -135.0, -35.0, 90.0 };
      int[] kinds = new int[] { 0, 1, 0 };
      int[] fbs = new int[] { 1, 1, 2 };
      double[] spans = new double[] { 15.0, 13.0, 17.0 };
      for (int i = 0; i < MaxTracks; i++) {
        var m = markers[i];
        if (i < 3) {
          m.Active = true; m.TrackId = -1 - i; m.LastLiveMs = 0;
          m.AngleDeg = angles[i]; m.CueKind = kinds[i]; m.FbCode = fbs[i];
          m.Strength = 0.88; m.Visibility = 1.0; m.HalfSpanDeg = spans[i];
          ApplyMarkerVisual(m, HaloAlpha);
        } else {
          m.Active = false; m.Visibility = 0.0;
          ApplyMarkerVisual(m, HaloAlpha);
        }
      }
      centerArcLeft.Opacity = 0.0;
      centerArcRight.Opacity = centerHalo.Opacity = 0.0;
    }

    void FadeMarker(VisualMarkerSlot m, long now, double deltaYaw) {
      if (!m.Active) return;
      if (m.FbCode != 0 && Math.Abs(deltaYaw) > 0.05 && Math.Abs(deltaYaw) < 40.0) {
        m.AngleDeg = ((m.AngleDeg - deltaYaw) % 360.0 + 540.0) % 360.0 - 180.0;
      }
      m.Visibility = MarkerLayout.Afterglow(now - m.LastLiveMs, m.CueKind);
      if (m.Visibility < 0.04) m.Active = false;
      ApplyMarkerVisual(m, HaloAlpha);
    }

    public void RefreshLastState(bool isRunning, bool isPinned) {
      RenderState(lastText, lastBadge, lastL, lastR, lastPos, lastSignal, lastSelfFire, 0, 0, null, 0, null, isRunning, isPinned, 0.0, 0.0, false);
    }

    public void RenderState(
      string text, string badge, double l, double r, double pos,
      bool signal, bool selfFire, int singleFbState,
      int trackCount, TrackRecord[] tracks,
      int multiFbCount, TrackFbRecord[] trackFbs,
      bool isRunning, bool isPinned, double singleBearing = 0.0,
      double listenerYaw = 0.0, bool yawValid = false) {
      if (lastRunning != isRunning) {
        lastRunning = isRunning;
        UpdateHint(isPinned);
      }
      lastText = text; lastBadge = badge; lastL = l; lastR = r; lastPos = pos;
      lastSignal = signal; lastSelfFire = selfFire; lastTrackCount = trackCount;

      double deltaYaw = 0.0;
      if (yawValid && !double.IsNaN(listenerYaw) && !double.IsInfinity(listenerYaw)) {
        if (hasPrevYaw) deltaYaw = ((listenerYaw - prevYawDeg) % 360.0 + 540.0) % 360.0 - 180.0;
        prevYawDeg = listenerYaw;
        hasPrevYaw = true;
      } else {
        hasPrevYaw = false;
      }

      label.Text = text;
      if (badgeClock.IsRunning && badgeClock.ElapsedMilliseconds < 2500) badge = subBadge.Text;
      subBadge.Text = badge;
      subBadge.Visibility = string.IsNullOrEmpty(badge) ? Visibility.Collapsed : Visibility.Visible;
      leftBar.Value = Meter(l);
      rightBar.Value = Meter(r);

      double p = Clamp(pos, -1, 1);
      PanSmooth = selfFire ? 0.0 : PanSmooth + (p - PanSmooth) * 0.45;
      double strength = signal ? Clamp(Math.Max(Meter(l), Meter(r)) / 72.0, 0.30, 1.0) : 0.0;
      selfFireBar.Opacity = (signal && selfFire) ? Clamp(HaloAlpha * 0.90, 0.28, 0.88) : 0.0;

      long renderMs = StereoIpcClient.UtcNowMs();
      if (!signal && trackCount == 0) {
        lastHadResolved = false;
        if (!isRunning && !isPinned && renderMs < PreviewUntilMs) {
          ShowMultiPreview();
        } else {
          for (int i = 0; i < MaxTracks; i++) FadeMarker(markers[i], renderMs, deltaYaw);
          centerArcLeft.Opacity = 0.0;
          centerArcRight.Opacity = centerHalo.Opacity = 0.0;
        }
        return;
      }

      int effCount = 0;
      if (tracks != null && trackCount > 0) {
        int rawCount = Math.Min(MaxTracks, trackCount);
        for (int i = 0; i < rawCount; i++) {
          int fbCode = 0;
          double relDeg = 0.0, conf = 0.0, spread = 0.0;
          if (FbEnabled && trackFbs != null) {
            for (int j = 0; j < multiFbCount; j++) {
              if (trackFbs[j].TrackId == tracks[i].TrackId) {
                fbCode = trackFbs[j].FbCode;
                relDeg = trackFbs[j].AlphaRelDeg;
                conf = trackFbs[j].Confidence;
                spread = trackFbs[j].SpreadDeg;
                break;
              }
            }
          }
          int validFb = MarkerLayout.ValidBearing(fbCode, relDeg) ? fbCode : 0;
          // In 360-only mode (FbEnabled), suppress unresolved left/right-only tracks so only
          // verified 360 bearings are displayed and fading 360 markers decay smoothly.
          if (FbEnabled && validFb == 0) continue;
          effTracks[effCount] = tracks[i];
          effFbs[effCount] = validFb;
          effRelDeg[effCount] = relDeg;
          effConf[effCount] = conf;
          effSpread[effCount] = spread;
          effCount++;
        }
      } else if (tracks == null && signal && !selfFire && (FbEnabled ? MarkerLayout.ValidBearing(singleFbState, singleBearing) : (singleFbState != 0 || Math.Abs(PanSmooth) > 0.13))) {
        effCount = 1;
        effTracks[0].TrackId = -1;
        effTracks[0].CueKind = 0;
        effTracks[0].ULat = PanSmooth;
        effTracks[0].Strength = strength;
        effFbs[0] = FbEnabled ? singleFbState : 0;
        effRelDeg[0] = singleBearing;
        effConf[0] = 0.85;
        effSpread[0] = 10.0;
      }
      lastHadResolved = effCount > 0;

      Array.Clear(slotMatched, 0, slotMatched.Length);
      for (int i = 0; i < effCount; i++) {
        layoutIds[i] = effTracks[i].TrackId;
        layoutSides[i] = effFbs[i] != 0 ? 0 : (effTracks[i].ULat < 0.0 ? -1 : 1);
      }

      for (int i = 0; i < effCount; i++) {
        TrackRecord tr = effTracks[i];
        int fbCode = effFbs[i];
        double targetAngle = MarkerLayout.Angle(fbCode, effRelDeg[i], tr.ULat,
          MarkerLayout.Offset(layoutIds, layoutSides, effCount, i));
        double targetSpan = MarkerLayout.SpanFromSpread(fbCode != 0 ? effSpread[i] : 0.0, tr.Strength, tr.ULat, effCount >= 2);

        int slot = -1;
        for (int s = 0; s < MaxTracks; s++) {
          if (markers[s].Active && !slotMatched[s] && markers[s].TrackId == tr.TrackId) { slot = s; break; }
        }
        if (slot < 0) {
          double minVis = 1e9;
          for (int s = 0; s < MaxTracks; s++) {
            if (!markers[s].Active && !slotMatched[s]) { slot = s; break; }
            bool reserved = false;
            for (int j = i + 1; j < effCount; j++)
              if (layoutIds[j] == markers[s].TrackId) { reserved = true; break; }
            if (!reserved && !slotMatched[s] && markers[s].Visibility < minVis) { minVis = markers[s].Visibility; slot = s; }
          }
        }
        if (slot >= 0) {
          slotMatched[slot] = true;
          var m = markers[slot];
          bool isNew = !m.Active || m.TrackId != tr.TrackId;
          m.Active = true;
          m.TrackId = tr.TrackId;
          m.LastLiveMs = renderMs;
          m.CueKind = tr.CueKind;
          m.AngleDeg = MarkerLayout.Follow(m.AngleDeg, targetAngle, m.FbCode, fbCode, isNew);
          m.FbCode = fbCode;
          m.Confidence = isNew ? effConf[i] : (m.Confidence + (effConf[i] - m.Confidence) * 0.45);
          m.SpreadDeg = isNew ? effSpread[i] : (m.SpreadDeg + (effSpread[i] - m.SpreadDeg) * 0.45);
          m.Strength = isNew ? tr.Strength : (m.Strength + (tr.Strength - m.Strength) * 0.50);
          m.HalfSpanDeg = isNew ? targetSpan : (m.HalfSpanDeg + (targetSpan - m.HalfSpanDeg) * 0.45);
          m.Visibility = 1.0;
          ApplyMarkerVisual(m, HaloAlpha);
        }
      }

      for (int s = 0; s < MaxTracks; s++) {
        if (!slotMatched[s]) FadeMarker(markers[s], renderMs, deltaYaw);
      }

      bool showCentered = !FbEnabled && signal && !selfFire && singleFbState == 0 && effCount == 0 && Math.Abs(PanSmooth) <= 0.13;
      double cOp = showCentered ? Clamp(0.32 * strength * HaloAlpha, 0.0, 0.42) : 0.0;
      centerHalo.Opacity = 0.0;
      centerArcLeft.Opacity = centerArcRight.Opacity = cOp;
    }
  }
}
