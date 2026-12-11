// Roller demo for SICK Ruler3020 + Omron E6B2 (1000 P/R on a 228 mm roller).
//
// Three panes update as the roller turns — no record button:
//   1. Live reflectance (each encoder-driven frame)
//   2. Last depth (range) image for that same frame
//   3. Depth profile across the belt (Z vs X) from the middle row
//
// One roller revolution = 1000 encoder counts. The camera delivers 3 frames
// per revolution by stacking Height = 333 profiles per frame (999 counts;
// the leftover count drifts one pulse per turn and is ignored).
//
// C# 5 / .NET Framework.

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Sick.GenIStream;

namespace SickRulerScripts
{
    internal static class RollerDemoSettings
    {
        // Mechanical setup
        public const int PulsesPerRevolution = 1000;
        public const int ImagesPerRevolution = 3;
        public const float RollerCircumferenceMm = 228f;
        public const float EncoderResolutionMm =
            RollerCircumferenceMm / PulsesPerRevolution; // 0.228
        public const uint EncoderDivider = 1;

        // Profiles per camera frame = one third of a revolution (integer).
        public static readonly uint ProfilesPerFrame =
            (uint)(PulsesPerRevolution / ImagesPerRevolution); // 333

        public const float ExposureUs = 100f;
        public const uint LaserPowerPercent = 100;
        public const uint DetectionThreshold = 20;
        public const int DiscoveryTimeoutMs = 3000;
        public const int GrabTimeoutMs = 5000;

        // CLI freerun mode: fixed line rate when encoder wiring is unavailable.
        // 333 profiles @ 500 Hz ≈ 0.67 s per depth frame.
        public const float FreeRunLineRateHz = 500f;

        // Soft ceiling for plot / colour auto-scale (mm). Real window is chosen
        // per frame from the residual distribution so the graph stays in view.
        public const double ProfileResidualHalfRangeMm = 5.0;
        public const double ProfileMinHalfRangeMm = 0.25;

        // Outliers farther than this from the robust mid-plane are ignored for
        // the tilt fit only (they still appear on the plot if within the scale).
        public const double ProfileFitInlierMm = 3.0;

        // Max height when stretching the depth map to true mm aspect.
        public const int MaxDepthDisplayHeight = 8192;
    }

    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string cameraIp;
            bool freeRun;
            ParseArgs(args, out cameraIp, out freeRun);
            Application.Run(new RollerDemoForm(cameraIp, freeRun));
        }

        // IP optional; freerun / free-run / --free-run enables line-rate mode.
        // Examples: roller_demo.exe
        //           roller_demo.exe 169.254.0.82
        //           roller_demo.exe freerun
        //           roller_demo.exe 169.254.0.82 freerun
        private static void ParseArgs(string[] args, out string cameraIp, out bool freeRun)
        {
            cameraIp = "";
            freeRun = false;
            if (args == null)
            {
                return;
            }
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i] == null ? "" : args[i].Trim();
                if (a.Length == 0)
                {
                    continue;
                }
                string key = a.TrimStart('-').Replace("_", "").Replace("-", "")
                    .ToLowerInvariant();
                if (key == "freerun" || key == "noencoder")
                {
                    freeRun = true;
                    continue;
                }
                if (cameraIp.Length == 0)
                {
                    cameraIp = a;
                }
            }
        }
    }

    internal sealed class RollerDemoForm : Form
    {
        private readonly string producerFile;
        private readonly string cameraIp;
        private readonly bool useEncoder;
        private readonly object gate = new object();

        private ICamera camera;
        private FrameGrabber grabber;
        private Thread grabThread;
        private volatile bool run;
        private volatile bool closing;

        private Label statusLabel;
        private Label liveCaption;
        private Label depthCaption;
        private Label profileCaption;
        private PictureBox liveBox;
        private PictureBox depthBox;
        private ColorScalePanel depthScale;
        private ProfilePanel profilePanel;
        private PictureBox logoBox;
        private Button stopMotorButton;
        private Button runMotorButton;
        private double lastColorHalfMm = RollerDemoSettings.ProfileResidualHalfRangeMm;

        private long startEncoder;
        private bool haveStartEncoder;
        private int frameInRevolution; // 1..3
        private int revolutionCount;
        private int framesSeen;
        private volatile bool motorBusy;
        private volatile bool motorHalted;

        public RollerDemoForm(string cameraIp, bool freeRun)
        {
            this.cameraIp = cameraIp == null ? "" : cameraIp.Trim();
            useEncoder = !freeRun;
            producerFile = Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory, "SICKGigEVisionTL.cti");

            Text = "Roller demo — 3 depth frames per revolution";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1400, 860);
            MinimumSize = new Size(1100, 700);
            Font = new Font("Segoe UI", 10f);
            BackColor = Color.FromArgb(28, 30, 34);
            ForeColor = Color.Gainsboro;
            BuildLayout();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            SetStatus("Looking for the camera...");
            ThreadPool.QueueUserWorkItem(delegate { ConnectWorker(); });
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            closing = true;
            StopGrab();
            // Leave the Nucleo running if we had halted it for the demo.
            if (motorHalted)
            {
                try { NucleoMotor.Continue(); }
                catch (Exception) { }
                motorHalted = false;
            }
            if (camera != null)
            {
                camera.Dispose();
                camera = null;
            }
            base.OnFormClosing(e);
        }

        private void BuildLayout()
        {
            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.ColumnCount = 1;
            root.RowCount = 2;
            root.Padding = new Padding(10);
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 80f));

            TableLayoutPanel panes = new TableLayoutPanel();
            panes.Dock = DockStyle.Fill;
            panes.ColumnCount = 3;
            panes.RowCount = 1;
            panes.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34f));
            panes.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36f));
            panes.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30f));

            panes.Controls.Add(
                MakePane("Live reflectance (true mm aspect)", out liveCaption, out liveBox), 0, 0);
            panes.Controls.Add(MakeDepthPane(), 1, 0);
            panes.Controls.Add(
                MakePlotPane(
                    "Across-belt profile — tilt removed (auto scale)",
                    out profileCaption, out profilePanel), 2, 0);

            Panel footer = new Panel();
            footer.Dock = DockStyle.Fill;
            footer.BackColor = Color.FromArgb(22, 24, 28);
            footer.Padding = new Padding(8, 4, 8, 4);

            logoBox = new PictureBox();
            logoBox.Dock = DockStyle.Right;
            logoBox.Width = 168;
            logoBox.SizeMode = PictureBoxSizeMode.Zoom;
            logoBox.BackColor = Color.Transparent;
            TryLoadLogo(logoBox);

            // Nucleo ST-LINK halt/continue via pyocd (does not rewrite flash).
            Panel motorPanel = new Panel();
            motorPanel.Dock = DockStyle.Right;
            motorPanel.Width = 220;
            motorPanel.Padding = new Padding(8, 10, 8, 10);

            stopMotorButton = new Button();
            stopMotorButton.Text = "Stop motor";
            stopMotorButton.Width = 96;
            stopMotorButton.Height = 36;
            stopMotorButton.Location = new Point(8, 12);
            stopMotorButton.FlatStyle = FlatStyle.Flat;
            stopMotorButton.BackColor = Color.FromArgb(140, 48, 48);
            stopMotorButton.ForeColor = Color.White;
            stopMotorButton.FlatAppearance.BorderSize = 0;
            stopMotorButton.Click += OnStopMotorClick;

            runMotorButton = new Button();
            runMotorButton.Text = "Run motor";
            runMotorButton.Width = 96;
            runMotorButton.Height = 36;
            runMotorButton.Location = new Point(112, 12);
            runMotorButton.FlatStyle = FlatStyle.Flat;
            runMotorButton.BackColor = Color.FromArgb(48, 110, 72);
            runMotorButton.ForeColor = Color.White;
            runMotorButton.FlatAppearance.BorderSize = 0;
            runMotorButton.Click += OnRunMotorClick;

            motorPanel.Controls.Add(stopMotorButton);
            motorPanel.Controls.Add(runMotorButton);

            statusLabel = new Label();
            statusLabel.Dock = DockStyle.Fill;
            statusLabel.Padding = new Padding(4, 8, 12, 4);
            statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            statusLabel.ForeColor = Color.Gainsboro;
            statusLabel.Text = "Starting...";

            footer.Controls.Add(statusLabel);
            footer.Controls.Add(motorPanel);
            footer.Controls.Add(logoBox);

            root.Controls.Add(panes, 0, 0);
            root.Controls.Add(footer, 0, 1);
            Controls.Add(root);
        }

        private static void TryLoadLogo(PictureBox box)
        {
            string[] candidates = new string[]
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "faclon_labs_logo.png"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "assets", "faclon_labs_logo.png"),
                Path.GetFullPath(Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory, "..", "assets", "faclon_labs_logo.png"))
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                try
                {
                    if (File.Exists(candidates[i]))
                    {
                        // Clone so the file is not locked for later rebuilds.
                        using (Bitmap loaded = new Bitmap(candidates[i]))
                        {
                            box.Image = new Bitmap(loaded);
                        }
                        return;
                    }
                }
                catch (Exception)
                {
                }
            }
        }

        private Panel MakePane(string title, out Label caption, out PictureBox box)
        {
            Panel host = new Panel();
            host.Dock = DockStyle.Fill;
            host.Padding = new Padding(8);
            host.BackColor = Color.FromArgb(36, 38, 42);
            host.Margin = new Padding(4);

            caption = new Label();
            caption.Dock = DockStyle.Top;
            caption.Height = 28;
            caption.Text = title;
            caption.ForeColor = Color.White;
            caption.Font = new Font("Segoe UI Semibold", 11f);

            box = new PictureBox();
            box.Dock = DockStyle.Fill;
            box.BackColor = Color.Black;
            box.SizeMode = PictureBoxSizeMode.Zoom;

            host.Controls.Add(box);
            host.Controls.Add(caption);
            return host;
        }

        private Panel MakeDepthPane()
        {
            Panel host = new Panel();
            host.Dock = DockStyle.Fill;
            host.Padding = new Padding(8);
            host.BackColor = Color.FromArgb(36, 38, 42);
            host.Margin = new Padding(4);

            depthCaption = new Label();
            depthCaption.Dock = DockStyle.Top;
            depthCaption.Height = 28;
            depthCaption.Text = "Depth residual colour map";
            depthCaption.ForeColor = Color.White;
            depthCaption.Font = new Font("Segoe UI Semibold", 11f);

            Panel body = new Panel();
            body.Dock = DockStyle.Fill;

            depthScale = new ColorScalePanel();
            depthScale.Dock = DockStyle.Right;
            depthScale.Width = 56;
            depthScale.SetRange(lastColorHalfMm);

            depthBox = new PictureBox();
            depthBox.Dock = DockStyle.Fill;
            depthBox.BackColor = Color.Black;
            depthBox.SizeMode = PictureBoxSizeMode.Zoom;

            body.Controls.Add(depthBox);
            body.Controls.Add(depthScale);

            host.Controls.Add(body);
            host.Controls.Add(depthCaption);
            return host;
        }

        private Panel MakePlotPane(string title, out Label caption, out ProfilePanel panel)
        {
            Panel host = new Panel();
            host.Dock = DockStyle.Fill;
            host.Padding = new Padding(8);
            host.BackColor = Color.FromArgb(36, 38, 42);
            host.Margin = new Padding(4);

            caption = new Label();
            caption.Dock = DockStyle.Top;
            caption.Height = 28;
            caption.Text = title;
            caption.ForeColor = Color.White;
            caption.Font = new Font("Segoe UI Semibold", 11f);

            // Inner clip host so the plot cannot paint outside the pane.
            Panel clip = new Panel();
            clip.Dock = DockStyle.Fill;
            clip.BackColor = Color.FromArgb(18, 20, 24);
            clip.Padding = new Padding(2);

            panel = new ProfilePanel();
            panel.Dock = DockStyle.Fill;

            clip.Controls.Add(panel);
            host.Controls.Add(clip);
            host.Controls.Add(caption);
            return host;
        }

        private void ConnectWorker()
        {
            try
            {
                CameraDiscovery discovery =
                    CameraDiscovery.CreateFromProducerFile(producerFile);
                DiscoveredCameraList found = discovery.ScanForCameras(
                    TimeSpan.FromMilliseconds(RollerDemoSettings.DiscoveryTimeoutMs));
                if (found.Count == 0)
                {
                    throw new InvalidOperationException(
                        "No SICK camera found. Close Stream Setup / TwinCAT / live_view first.");
                }

                DiscoveredCamera info = found[0];
                if (cameraIp.Length > 0)
                {
                    for (int i = 0; i < found.Count; i++)
                    {
                        if (string.Format("{0}", found[i].IpAddress) == cameraIp)
                        {
                            info = found[i];
                            break;
                        }
                    }
                }

                camera = discovery.ConnectTo(info);
                ConfigureCamera();
                if (closing)
                {
                    return;
                }

                string model = info.Model + "  " + info.IpAddress;
                BeginInvoke(new Action(delegate
                {
                    Text = "Roller demo — " + model;
                    SetStatus(
                        RollerDemoSettings.EncoderResolutionMm.ToString("0.###")
                        + " mm/count, Height "
                        + RollerDemoSettings.ProfilesPerFrame
                        + " (= 1/" + RollerDemoSettings.ImagesPerRevolution
                        + " revolution ≈ "
                        + (RollerDemoSettings.RollerCircumferenceMm
                           / RollerDemoSettings.ImagesPerRevolution).ToString("0.#")
                        + " mm). Turn the roller.");
                }));
                StartGrab();
            }
            catch (Exception ex)
            {
                if (!closing && IsHandleCreated)
                {
                    BeginInvoke(new Action(delegate
                    {
                        SetStatus(ex.Message);
                        MessageBox.Show(this, ex.Message, "Roller demo");
                    }));
                }
            }
        }

        private void ConfigureCamera()
        {
            camera.WithRegisterStreaming(delegate(CameraParameters parameters)
            {
                parameters.DeviceScanType.Set(DeviceScanType.LINESCAN_3D);
                parameters.AcquisitionMode.Set(AcquisitionMode.CONTINUOUS);
                parameters.ChunkModeActive.Set(true);
                parameters.AcquisitionStopMode.Set(AcquisitionStopMode.COMPLETE);

                var sensor = parameters.Region(RegionId.REGION_1);
                sensor.OffsetX.Set(sensor.OffsetX.GetMin());
                sensor.OffsetY.Set(sensor.OffsetY.GetMin());
            });
            camera.WithRegisterStreaming(delegate(CameraParameters parameters)
            {
                var sensor = parameters.Region(RegionId.REGION_1);
                sensor.Width.Set(sensor.Width.GetMax());
                sensor.Height.Set(sensor.Height.GetMax());
                sensor.ExposureTime.Set(RollerDemoSettings.ExposureUs);

                var extraction = parameters.Region(RegionId.SCAN_3D_EXTRACTION_1);
                extraction.Height.Set(RollerDemoSettings.ProfilesPerFrame);
                extraction.Component(ComponentId.RANGE).PixelFormat.Set(
                    Sick.GenIStream.PixelFormat.COORD_3D_C16);
                extraction.Component(ComponentId.REFLECTANCE).ComponentEnable.Set(true);

                parameters.Scan3dExtraction(Scan3dExtractionId.SCAN_3D_EXTRACTION_1)
                    .DetectionThreshold.Set(RollerDemoSettings.DetectionThreshold);
                parameters.Scan3dExtraction(Scan3dExtractionId.SCAN_3D_EXTRACTION_1)
                    .Scan3dOutputMode.Set(Scan3dOutputMode.RECTIFIED_C);
                parameters.LaserPower.Set(RollerDemoSettings.LaserPowerPercent);

                parameters.Line(LineId.ENCODER_A_INPUT).LineFormat.Set(LineFormat.LINE_24V);
                parameters.Line(LineId.ENCODER_B_INPUT).LineFormat.Set(LineFormat.LINE_24V);
                // A-only: B is often unwired on the roller bench; FourPhase stays at 0.
                parameters.EncoderOutputMode.Set(EncoderOutputMode.MOTION);
                parameters.EncoderMode.Set(EncoderMode.SINGLE_CHANNEL);
                parameters.EncoderDivider.Set(RollerDemoSettings.EncoderDivider);
                parameters.EncoderResolution.Set(RollerDemoSettings.EncoderResolutionMm);

                parameters.Trigger(TriggerId.FRAME_START).TriggerMode.Set(TriggerMode.OFF);
                ApplyLineTrigger(parameters, useEncoder);
            });
            if (!useEncoder)
            {
                ApplyFreeRunLineRate();
            }
        }

        private static void ApplyLineTrigger(CameraParameters parameters, bool encoder)
        {
            var line = parameters.Trigger(TriggerId.LINE_START);
            line.TriggerMode.Set(TriggerMode.OFF);
            if (encoder)
            {
                line.TriggerSource.Set(TriggerSource.ENCODER);
                line.TriggerMode.Set(TriggerMode.ON);
            }
        }

        private void ApplyFreeRunLineRate()
        {
            camera.WithRegisterStreaming(delegate(CameraParameters parameters)
            {
                float maxRate = parameters.MaxLineRate.Get();
                float minRate = parameters.AcquisitionLineRate.GetMin();
                float rate = RollerDemoSettings.FreeRunLineRateHz;
                if (rate > maxRate)
                {
                    rate = maxRate;
                }
                if (rate < minRate)
                {
                    rate = minRate;
                }
                parameters.AcquisitionLineRate.Set(rate);
            });
        }

        private void StartGrab()
        {
            lock (gate)
            {
                if (closing || camera == null || run)
                {
                    return;
                }
                grabber = camera.CreateFrameGrabber();
                grabber.Start();
                run = true;
                FrameGrabber local = grabber;
                grabThread = new Thread(delegate() { GrabLoop(local); });
                grabThread.IsBackground = true;
                grabThread.Name = "RollerGrab";
                grabThread.Start();
            }
        }

        private void StopGrab()
        {
            Thread toJoin = null;
            FrameGrabber toStop = null;
            lock (gate)
            {
                run = false;
                toStop = grabber;
                toJoin = grabThread;
            }
            if (toStop != null)
            {
                try { toStop.Stop(); }
                catch (Exception) { }
            }
            if (toJoin != null && toJoin.IsAlive && Thread.CurrentThread != toJoin)
            {
                toJoin.Join(4000);
            }
            lock (gate)
            {
                if (grabber != null)
                {
                    grabber.Dispose();
                    grabber = null;
                }
                grabThread = null;
            }
        }

        private void GrabLoop(FrameGrabber localGrabber)
        {
            while (run)
            {
                try
                {
                    GrabResult result = localGrabber.GrabNext(
                        TimeSpan.FromMilliseconds(RollerDemoSettings.GrabTimeoutMs));
                    if (!run)
                    {
                        break;
                    }
                    if (result.HasTimedOut() || result.HasAborted() || !result.HasFrame())
                    {
                        if (IsHandleCreated && !closing)
                        {
                            BeginInvoke(new Action(delegate
                            {
                                SetStatus(
                                    "Waiting for motion. "
                                    + RollerDemoSettings.ProfilesPerFrame
                                    + " profiles → one depth frame ("
                                    + (RollerDemoSettings.RollerCircumferenceMm
                                       / RollerDemoSettings.ImagesPerRevolution).ToString("0.#")
                                    + " mm of travel).");
                            }));
                        }
                        continue;
                    }

                    IFrame frame = result.GetOrThrow(false);
                    try
                    {
                        Present(frame);
                    }
                    finally
                    {
                        frame.Release();
                    }
                }
                catch (Exception ex)
                {
                    if (!run || closing)
                    {
                        break;
                    }
                    if (IsHandleCreated && !closing)
                    {
                        string message = ex.Message;
                        BeginInvoke(new Action(delegate { SetStatus(message); }));
                    }
                    break;
                }
            }
        }

        private void Present(IFrame frame)
        {
            UpdateRevolutionCounters(frame);

            IComponent range = frame.GetRange();
            int width = (int)range.GetWidth();
            int height = (int)range.GetDeliveredHeight();
            ushort[] raw = ReadUInt16(range, width, height);
            AxisTransform zAxis = range.GetCoordinateSystem().C.Transform;
            AxisTransform xAxis = range.GetCoordinateSystem().A.Transform;

            double columnPitch = Math.Abs(xAxis.Apply(1.0) - xAxis.Apply(0.0));
            if (columnPitch < 0.02 || columnPitch > 2.0)
            {
                columnPitch = 0.077781476;
            }
            double rowPitch = RollerDemoSettings.EncoderResolutionMm
                * RollerDemoSettings.EncoderDivider;

            Bitmap liveBitmap = null;
            try
            {
                liveBitmap = MakeReflectanceBitmap(frame.GetReflectance());
            }
            catch (NotAvailableException)
            {
                liveBitmap = MakeRangeBitmap(raw, width, height, zAxis);
            }
            liveBitmap = ResampleToMmAspect(liveBitmap, columnPitch, rowPitch);

            double colorHalfMm;
            Bitmap depthBitmap = MakeNormalizedDepthBitmap(
                raw, width, height, zAxis, xAxis, rowPitch,
                RollerDemoSettings.ProfileResidualHalfRangeMm, out colorHalfMm);
            depthBitmap = ResampleToMmAspect(depthBitmap, columnPitch, rowPitch);
            lastColorHalfMm = colorHalfMm;

            double[] acrossX;
            double[] acrossZ;
            BuildMidRowProfile(raw, width, height, zAxis, xAxis, out acrossX, out acrossZ);
            acrossZ = DetrendResiduals(acrossX, acrossZ);
            double plotHalf = RobustHalfRange(
                acrossZ,
                RollerDemoSettings.ProfileMinHalfRangeMm,
                RollerDemoSettings.ProfileResidualHalfRangeMm);

            double validPct = ValidPercent(raw);
            int sector = frameInRevolution;
            int rev = revolutionCount;
            int seen = framesSeen;
            double travelMm = height * rowPitch;
            double widthMm = width * columnPitch;
            string caption =
                "Rev " + rev
                + "  ·  frame " + sector + "/" + RollerDemoSettings.ImagesPerRevolution
                + "  ·  "
                + widthMm.ToString("0.#") + " × " + travelMm.ToString("0.#")
                + " mm  ·  valid "
                + validPct.ToString("0.0") + "%";

            if (closing || !IsHandleCreated)
            {
                if (liveBitmap != null)
                {
                    liveBitmap.Dispose();
                }
                if (depthBitmap != null)
                {
                    depthBitmap.Dispose();
                }
                return;
            }

            Bitmap liveImage = liveBitmap;
            Bitmap depthImage = depthBitmap;
            BeginInvoke(new Action(delegate
            {
                SwapImage(liveBox, liveImage);
                SwapImage(depthBox, depthImage);
                depthScale.SetRange(lastColorHalfMm);
                profilePanel.SetProfile(
                    acrossX, acrossZ, "Across X mm", "ΔZ mm", plotHalf);
                liveCaption.Text = "Live reflectance (mm aspect) — " + caption;
                depthCaption.Text =
                    "Depth colour map (±"
                    + lastColorHalfMm.ToString("0.##")
                    + " mm scale) — frame "
                    + sector + "/" + RollerDemoSettings.ImagesPerRevolution;
                profileCaption.Text =
                    "Across-belt profile (±"
                    + plotHalf.ToString("0.##")
                    + " mm, auto) — frame "
                    + sector + "/" + RollerDemoSettings.ImagesPerRevolution;
                SetStatus(
                    "Frames " + seen
                    + "  |  revolution " + rev
                    + "  |  sector " + sector + "/" + RollerDemoSettings.ImagesPerRevolution
                    + "  |  aspect "
                    + widthMm.ToString("0.#") + "×" + travelMm.ToString("0.#") + " mm"
                    + "  |  residual ±"
                    + RollerDemoSettings.ProfileResidualHalfRangeMm.ToString("0.#")
                    + " mm");
            }));
        }

        private void UpdateRevolutionCounters(IFrame frame)
        {
            framesSeen++;
            long encoder = 0;
            bool haveEncoder = false;
            try
            {
                LineMetadataList meta = frame.GetLineMetadata();
                if (meta != null && meta.Count > 0)
                {
                    encoder = Convert.ToInt64(meta[meta.Count - 1].EncoderValue);
                    haveEncoder = true;
                }
            }
            catch (Exception)
            {
            }

            if (!haveEncoder)
            {
                try
                {
                    encoder = Convert.ToInt64(
                        camera.GetCameraParameters().EncoderValue.Get());
                    haveEncoder = true;
                }
                catch (Exception)
                {
                }
            }

            // Without encoder drive, sector from frame index; else use position.
            if (useEncoder && haveEncoder)
            {
                if (!haveStartEncoder)
                {
                    startEncoder = encoder;
                    haveStartEncoder = true;
                }
                long delta = encoder - startEncoder;
                if (delta < 0)
                {
                    delta = -delta;
                }
                long mod = delta % RollerDemoSettings.PulsesPerRevolution;
                frameInRevolution = (int)(mod / RollerDemoSettings.ProfilesPerFrame) + 1;
                if (frameInRevolution > RollerDemoSettings.ImagesPerRevolution)
                {
                    frameInRevolution = RollerDemoSettings.ImagesPerRevolution;
                }
                revolutionCount = (int)(delta / RollerDemoSettings.PulsesPerRevolution) + 1;
            }
            else
            {
                frameInRevolution =
                    ((framesSeen - 1) % RollerDemoSettings.ImagesPerRevolution) + 1;
                revolutionCount =
                    ((framesSeen - 1) / RollerDemoSettings.ImagesPerRevolution) + 1;
            }
        }

        private static void BuildMidRowProfile(
            ushort[] raw, int width, int height,
            AxisTransform zAxis, AxisTransform xAxis,
            out double[] xs, out double[] zs)
        {
            int row = height / 2;
            xs = new double[width];
            zs = new double[width];
            for (int x = 0; x < width; x++)
            {
                xs[x] = xAxis.Apply(x);
                ushort code = raw[row * width + x];
                if (code == 0)
                {
                    zs[x] = double.NaN;
                }
                else
                {
                    double z = zAxis.Apply(code);
                    zs[x] = double.IsNaN(z) ? double.NaN : z;
                }
            }
        }

        /// <summary>
        /// Depth image in residual millimetres after removing a robust plane.
        /// Mid-gray = flat (ΔZ 0). Full black/white = ±halfRangeMm.
        /// </summary>
        private static Bitmap MakeNormalizedDepthBitmap(
            ushort[] raw, int width, int height,
            AxisTransform zAxis, AxisTransform xAxis, double rowPitchMm,
            double halfRangeMm, out double colorHalfMm)
        {
            double[] z = new double[width * height];
            double[] xm = new double[width * height];
            double[] ym = new double[width * height];
            for (int i = 0; i < z.Length; i++)
            {
                z[i] = double.NaN;
            }

            double[] scratch = new double[width * height];
            int nValid = 0;
            for (int y = 0; y < height; y++)
            {
                double yMm = y * rowPitchMm;
                for (int x = 0; x < width; x++)
                {
                    int i = y * width + x;
                    xm[i] = xAxis.Apply(x);
                    ym[i] = yMm;
                    ushort code = raw[i];
                    if (code == 0) continue;
                    double zz = zAxis.Apply(code);
                    if (double.IsNaN(zz)) continue;
                    z[i] = zz;
                    scratch[nValid++] = zz;
                }
            }

            if (nValid < 32)
            {
                colorHalfMm = halfRangeMm;
                return new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            }

            Array.Sort(scratch, 0, nValid);
            double median = scratch[nValid / 2];

            // Subsample for plane fit so a 3200×333 frame stays cheap.
            double sumX = 0, sumY = 0, sumZ = 0;
            double sumXX = 0, sumYY = 0, sumXY = 0, sumXZ = 0, sumYZ = 0;
            int used = 0;
            int step = Math.Max(1, (width * height) / 40000);
            for (int i = 0; i < z.Length; i += step)
            {
                if (double.IsNaN(z[i])) continue;
                if (Math.Abs(z[i] - median) > RollerDemoSettings.ProfileFitInlierMm) continue;
                double x = xm[i];
                double y = ym[i];
                double zz = z[i];
                sumX += x; sumY += y; sumZ += zz;
                sumXX += x * x; sumYY += y * y; sumXY += x * y;
                sumXZ += x * zz; sumYZ += y * zz;
                used++;
            }

            double a = 0, b = 0, c = median;
            if (used >= 32)
            {
                // Solve normal equations for z = a x + b y + c
                double n = used;
                double det =
                    sumXX * (sumYY * n - sumY * sumY)
                    - sumXY * (sumXY * n - sumY * sumX)
                    + sumX * (sumXY * sumY - sumYY * sumX);
                if (Math.Abs(det) > 1e-6)
                {
                    a = (
                        sumXZ * (sumYY * n - sumY * sumY)
                        - sumXY * (sumYZ * n - sumZ * sumY)
                        + sumX * (sumYZ * sumY - sumYY * sumZ)
                        ) / det;
                    b = (
                        sumXX * (sumYZ * n - sumZ * sumY)
                        - sumXZ * (sumXY * n - sumY * sumX)
                        + sumX * (sumXY * sumZ - sumYZ * sumX)
                        ) / det;
                    c = (
                        sumXX * (sumYY * sumZ - sumY * sumYZ)
                        - sumXY * (sumXY * sumZ - sumY * sumXZ)
                        + sumX * (sumXY * sumYZ - sumYY * sumXZ)
                        ) / det;
                }
            }

            if (halfRangeMm < 0.05) halfRangeMm = 0.05;

            // Residuals first, then stretch colour to this frame's real variation
            // (98th |ΔZ|) so small bumps use the full rainbow, not a thin green→red band.
            double[] residual = new double[z.Length];
            double[] absScratch = new double[z.Length];
            int nAbs = 0;
            for (int i = 0; i < z.Length; i++)
            {
                if (double.IsNaN(z[i]))
                {
                    residual[i] = double.NaN;
                    continue;
                }
                double r = z[i] - (a * xm[i] + b * ym[i] + c);
                residual[i] = r;
                double ar = Math.Abs(r);
                // Ignore dropout spikes when choosing the colour window.
                if (ar <= halfRangeMm)
                {
                    absScratch[nAbs++] = ar;
                }
            }

            double colorHalf = halfRangeMm;
            if (nAbs >= 32)
            {
                Array.Sort(absScratch, 0, nAbs);
                double p98 = absScratch[(int)((nAbs - 1) * 0.98)];
                // Floor so sensor noise alone does not explode the map.
                if (p98 < 0.15) p98 = 0.15;
                if (p98 > halfRangeMm) p98 = halfRangeMm;
                colorHalf = p98;
            }
            colorHalfMm = colorHalf;

            byte[] bgr = new byte[width * height * 3];
            for (int i = 0; i < residual.Length; i++)
            {
                if (double.IsNaN(residual[i])) continue;
                double t = residual[i] / colorHalf; // -1 .. +1 over this frame's span
                if (t < -1) t = -1;
                if (t > 1) t = 1;
                // Map [-1,1] → [0,1] for a sequential turbo-style spectrum.
                double u = 0.5 * (t + 1.0);
                byte red, green, blue;
                DepthColorMap.Turbo(u, out red, out green, out blue);
                int o = i * 3;
                bgr[o] = blue;
                bgr[o + 1] = green;
                bgr[o + 2] = red;
            }
            return BgrBitmap(width, height, bgr);
        }

        /// <summary>
        /// Remove a robust linear tilt so plots show true local height variation
        /// around a flat baseline (ΔZ ≈ 0). Far outliers become NaN gaps.
        /// </summary>
        private static double[] DetrendResiduals(double[] along, double[] z)
        {
            double[] residual = new double[z.Length];
            for (int i = 0; i < residual.Length; i++)
            {
                residual[i] = double.NaN;
            }

            // Median of valid Z for inlier gate.
            double[] scratch = new double[z.Length];
            int n = 0;
            for (int i = 0; i < z.Length; i++)
            {
                if (!double.IsNaN(z[i]))
                {
                    scratch[n++] = z[i];
                }
            }
            if (n < 8)
            {
                return residual;
            }
            Array.Sort(scratch, 0, n);
            double median = scratch[n / 2];

            double sumX = 0;
            double sumY = 0;
            double sumXX = 0;
            double sumXY = 0;
            int used = 0;
            for (int i = 0; i < z.Length; i++)
            {
                if (double.IsNaN(z[i])) continue;
                if (Math.Abs(z[i] - median) > RollerDemoSettings.ProfileFitInlierMm) continue;
                double x = along[i];
                sumX += x;
                sumY += z[i];
                sumXX += x * x;
                sumXY += x * z[i];
                used++;
            }
            if (used < 8)
            {
                return residual;
            }

            double denom = used * sumXX - sumX * sumX;
            if (Math.Abs(denom) < 1e-9)
            {
                return residual;
            }
            double slope = (used * sumXY - sumX * sumY) / denom;
            double intercept = (sumY - slope * sumX) / used;

            // Drop only extreme triangulation failures; let the plot auto-scale
            // handle ordinary height variation so nothing "runs off" the axis.
            double dropoutMm = RollerDemoSettings.ProfileResidualHalfRangeMm * 2.0;
            for (int i = 0; i < z.Length; i++)
            {
                if (double.IsNaN(z[i])) continue;
                double r = z[i] - (intercept + slope * along[i]);
                if (Math.Abs(r) > dropoutMm)
                {
                    residual[i] = double.NaN;
                }
                else
                {
                    residual[i] = r;
                }
            }
            return residual;
        }

        /// <summary>
        /// Half-range that fits most residuals (98th |ΔZ|) with padding, so the
        /// graph stays readable without clipping ordinary bumps.
        /// </summary>
        private static double RobustHalfRange(double[] values, double minHalf, double maxHalf)
        {
            double[] abs = new double[values.Length];
            int n = 0;
            for (int i = 0; i < values.Length; i++)
            {
                if (double.IsNaN(values[i])) continue;
                abs[n++] = Math.Abs(values[i]);
            }
            if (n < 8)
            {
                return minHalf;
            }
            Array.Sort(abs, 0, n);
            double p98 = abs[(int)((n - 1) * 0.98)];
            double half = p98 * 1.2;
            if (half < minHalf) half = minHalf;
            if (half > maxHalf) half = maxHalf;
            // Round up slightly so axis labels stay neat.
            if (half < 1.0)
            {
                half = Math.Ceiling(half * 20.0) / 20.0;
            }
            else
            {
                half = Math.Ceiling(half * 4.0) / 4.0;
            }
            if (half < minHalf) half = minHalf;
            if (half > maxHalf) half = maxHalf;
            return half;
        }

        /// <summary>
        /// Stretch image height so one displayed pixel is square in millimetres
        /// (column pitch vs encoder row pitch). Avoids the "squashed travel" look.
        /// Supports 8-bit gray and 24-bit BGR depth colour maps.
        /// </summary>
        private static Bitmap ResampleToMmAspect(
            Bitmap source, double columnPitchMm, double rowPitchMm)
        {
            if (source == null)
            {
                return null;
            }
            int srcW = source.Width;
            int srcH = source.Height;
            if (srcW < 2 || srcH < 1 || columnPitchMm < 1e-6 || rowPitchMm < 1e-6)
            {
                return source;
            }

            double physicalW = srcW * columnPitchMm;
            double physicalH = srcH * rowPitchMm;
            int dstW = srcW;
            int dstH = (int)Math.Round(dstW * physicalH / physicalW);
            if (dstH < 1) dstH = 1;
            int maxH = RollerDemoSettings.MaxDepthDisplayHeight;
            if (dstH > maxH)
            {
                double scale = (double)maxH / dstH;
                dstH = maxH;
                dstW = Math.Max(1, (int)Math.Round(dstW * scale));
            }
            if (dstH == srcH && dstW == srcW)
            {
                return source;
            }

            bool colour = source.PixelFormat == System.Drawing.Imaging.PixelFormat.Format24bppRgb
                || source.PixelFormat == System.Drawing.Imaging.PixelFormat.Format32bppRgb
                || source.PixelFormat == System.Drawing.Imaging.PixelFormat.Format32bppArgb;

            // High-quality stretch for colour depth maps (bicubic). Gray
            // reflectance stays nearest-neighbour via indexed path below.
            if (colour)
            {
                Bitmap dst = new Bitmap(
                    dstW, dstH, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using (Graphics g = Graphics.FromImage(dst))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.Clear(Color.Black);
                    g.DrawImage(source, new Rectangle(0, 0, dstW, dstH));
                }
                source.Dispose();
                return dst;
            }

            byte[] srcPix = new byte[srcW * srcH];
            if (source.PixelFormat == System.Drawing.Imaging.PixelFormat.Format8bppIndexed)
            {
                BitmapData data = source.LockBits(
                    new Rectangle(0, 0, srcW, srcH),
                    ImageLockMode.ReadOnly,
                    source.PixelFormat);
                for (int y = 0; y < srcH; y++)
                {
                    IntPtr row = new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride);
                    System.Runtime.InteropServices.Marshal.Copy(row, srcPix, y * srcW, srcW);
                }
                source.UnlockBits(data);
            }
            else
            {
                for (int y = 0; y < srcH; y++)
                {
                    for (int x = 0; x < srcW; x++)
                    {
                        srcPix[y * srcW + x] = source.GetPixel(x, y).R;
                    }
                }
            }
            source.Dispose();

            byte[] dstPix = new byte[dstW * dstH];
            for (int y = 0; y < dstH; y++)
            {
                int srcY = (int)((long)y * srcH / dstH);
                if (srcY >= srcH) srcY = srcH - 1;
                for (int x = 0; x < dstW; x++)
                {
                    int srcX = (int)((long)x * srcW / dstW);
                    if (srcX >= srcW) srcX = srcW - 1;
                    dstPix[y * dstW + x] = srcPix[srcY * srcW + srcX];
                }
            }
            return GrayBitmap(dstW, dstH, dstPix);
        }

        private static Bitmap BgrBitmap(int width, int height, byte[] bgr)
        {
            Bitmap bitmap = new Bitmap(
                width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            BitmapData data = bitmap.LockBits(
                new Rectangle(0, 0, width, height),
                ImageLockMode.WriteOnly,
                bitmap.PixelFormat);
            for (int y = 0; y < height; y++)
            {
                IntPtr row = new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride);
                System.Runtime.InteropServices.Marshal.Copy(bgr, y * width * 3, row, width * 3);
            }
            bitmap.UnlockBits(data);
            return bitmap;
        }

        private static double ValidPercent(ushort[] raw)
        {
            int valid = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] != 0)
                {
                    valid++;
                }
            }
            return raw.Length == 0 ? 0 : 100.0 * valid / raw.Length;
        }

        private static Bitmap MakeRangeBitmap(
            ushort[] raw, int width, int height, AxisTransform zAxis)
        {
            double zMin = zAxis.TransformedMin();
            double zMax = zAxis.TransformedMax();
            double span = zMax - zMin;
            if (span < 1e-9)
            {
                span = 1;
            }
            byte[] gray = new byte[width * height];
            for (int i = 0; i < gray.Length; i++)
            {
                if (raw[i] == 0)
                {
                    continue;
                }
                double z = zAxis.Apply(raw[i]);
                if (double.IsNaN(z))
                {
                    continue;
                }
                double scaled = (z - zMin) / span * 255.0;
                if (scaled < 1) scaled = 1;
                if (scaled > 255) scaled = 255;
                gray[i] = (byte)scaled;
            }
            return GrayBitmap(width, height, gray);
        }

        private static Bitmap MakeReflectanceBitmap(IComponent component)
        {
            int width = (int)component.GetWidth();
            int height = (int)component.GetDeliveredHeight();
            int bits = (int)component.GetBitsPerPixel();
            byte[] gray = new byte[width * height];
            if (bits == 8)
            {
                byte[] raw = ReadBytes(component, width, height, 1);
                int max = 1;
                for (int i = 0; i < raw.Length; i++)
                {
                    if (raw[i] > max) max = raw[i];
                }
                for (int i = 0; i < raw.Length; i++)
                {
                    gray[i] = (byte)(raw[i] * 255 / max);
                }
            }
            else if (bits == 16)
            {
                ushort[] raw = ReadUInt16(component, width, height);
                int max = 1;
                for (int i = 0; i < raw.Length; i++)
                {
                    if (raw[i] > max) max = raw[i];
                }
                for (int i = 0; i < raw.Length; i++)
                {
                    gray[i] = (byte)(raw[i] * 255 / max);
                }
            }
            else
            {
                throw new InvalidOperationException("Reflectance is " + bits + " bits.");
            }
            return GrayBitmap(width, height, gray);
        }

        private static ushort[] ReadUInt16(IComponent component, int width, int height)
        {
            byte[] bytes = ReadBytes(component, width, height, 2);
            ushort[] values = new ushort[width * height];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = (ushort)(bytes[i * 2] | (bytes[i * 2 + 1] << 8));
            }
            return values;
        }

        private static byte[] ReadBytes(IComponent component, int width, int height, int bpp)
        {
            int stride = (int)component.GetStride();
            byte[] pixels = new byte[width * height * bpp];
            IntPtr source = component.GetData();
            int rowBytes = width * bpp;
            for (int y = 0; y < height; y++)
            {
                IntPtr row = new IntPtr(source.ToInt64() + (long)y * stride);
                System.Runtime.InteropServices.Marshal.Copy(row, pixels, y * rowBytes, rowBytes);
            }
            return pixels;
        }

        private static Bitmap GrayBitmap(int width, int height, byte[] gray)
        {
            Bitmap bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format8bppIndexed);
            ColorPalette palette = bitmap.Palette;
            for (int i = 0; i < 256; i++)
            {
                palette.Entries[i] = Color.FromArgb(i, i, i);
            }
            bitmap.Palette = palette;
            BitmapData data = bitmap.LockBits(
                new Rectangle(0, 0, width, height),
                ImageLockMode.WriteOnly,
                bitmap.PixelFormat);
            for (int y = 0; y < height; y++)
            {
                IntPtr row = new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride);
                System.Runtime.InteropServices.Marshal.Copy(gray, y * width, row, width);
            }
            bitmap.UnlockBits(data);
            return bitmap;
        }

        private static void SwapImage(PictureBox box, Bitmap next)
        {
            System.Drawing.Image previous = box.Image;
            box.Image = next;
            if (previous != null)
            {
                previous.Dispose();
            }
        }

        private void SetStatus(string text)
        {
            statusLabel.Text = text;
        }

        private void OnStopMotorClick(object sender, EventArgs e)
        {
            RunMotorCommand(true);
        }

        private void OnRunMotorClick(object sender, EventArgs e)
        {
            RunMotorCommand(false);
        }

        private void RunMotorCommand(bool halt)
        {
            if (motorBusy || closing)
            {
                return;
            }
            motorBusy = true;
            stopMotorButton.Enabled = false;
            runMotorButton.Enabled = false;
            SetStatus(halt ? "Stopping motor..." : "Starting motor...");
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                try
                {
                    if (halt)
                    {
                        NucleoMotor.Halt();
                        motorHalted = true;
                    }
                    else
                    {
                        NucleoMotor.Continue();
                        motorHalted = false;
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                if (closing || !IsHandleCreated)
                {
                    motorBusy = false;
                    return;
                }
                BeginInvoke(new Action(delegate
                {
                    motorBusy = false;
                    stopMotorButton.Enabled = true;
                    runMotorButton.Enabled = true;
                    if (error != null)
                    {
                        SetStatus("Motor control failed: " + error);
                    }
                    else if (halt)
                    {
                        SetStatus("Motor stopped. Press Run motor to continue.");
                    }
                    else
                    {
                        SetStatus("Motor running.");
                    }
                }));
            });
        }
    }

    /// <summary>
    /// Halt / continue the Nucleo over ST-LINK using pyocd. Does not flash or erase.
    /// </summary>
    internal static class NucleoMotor
    {
        public static void Halt()
        {
            RunPyocd("halt");
        }

        public static void Continue()
        {
            RunPyocd("continue");
        }

        private static void RunPyocd(string command)
        {
            string pyocd = FindPyocd();
            if (pyocd == null)
            {
                throw new InvalidOperationException(
                    "pyocd not found. Install with: pip install pyocd");
            }

            ProcessStartInfo info = new ProcessStartInfo();
            info.FileName = pyocd;
            info.Arguments = "commander -t cortex_m -c " + command;
            info.UseShellExecute = false;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.CreateNoWindow = true;

            using (Process process = Process.Start(info))
            {
                if (process == null)
                {
                    throw new InvalidOperationException("Could not start pyocd.");
                }
                string stdout = process.StandardOutput.ReadToEnd();
                string stderr = process.StandardError.ReadToEnd();
                process.WaitForExit(20000);
                if (!process.HasExited)
                {
                    try { process.Kill(); }
                    catch (Exception) { }
                    throw new InvalidOperationException("pyocd timed out.");
                }
                if (process.ExitCode != 0)
                {
                    string detail = (stderr + " " + stdout).Trim();
                    if (detail.Length == 0)
                    {
                        detail = "exit " + process.ExitCode;
                    }
                    throw new InvalidOperationException(detail);
                }
            }
        }

        private static string FindPyocd()
        {
            string[] candidates = new string[]
            {
                "pyocd",
                "pyocd.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Programs\Python\Python312\Scripts\pyocd.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Programs\Python\Python311\Scripts\pyocd.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Programs\Python\Python310\Scripts\pyocd.exe")
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                string path = candidates[i];
                if (path.IndexOf('\\') >= 0 || path.IndexOf('/') >= 0)
                {
                    if (File.Exists(path))
                    {
                        return path;
                    }
                    continue;
                }
                try
                {
                    ProcessStartInfo whereInfo = new ProcessStartInfo();
                    whereInfo.FileName = "where.exe";
                    whereInfo.Arguments = path;
                    whereInfo.UseShellExecute = false;
                    whereInfo.RedirectStandardOutput = true;
                    whereInfo.CreateNoWindow = true;
                    using (Process where = Process.Start(whereInfo))
                    {
                        if (where == null)
                        {
                            continue;
                        }
                        string found = where.StandardOutput.ReadLine();
                        where.WaitForExit(5000);
                        if (where.ExitCode == 0 && !string.IsNullOrEmpty(found) && File.Exists(found.Trim()))
                        {
                            return found.Trim();
                        }
                    }
                }
                catch (Exception)
                {
                }
            }
            return null;
        }
    }

    /// <summary>Shared turbo colour map for depth residual images and the scale bar.</summary>
    internal static class DepthColorMap
    {
        public static void Turbo(double u, out byte red, out byte green, out byte blue)
        {
            if (u < 0) u = 0;
            if (u > 1) u = 1;

            double[] stops = new double[]
            {
                0.00, 0.10, 0.20, 0.30, 0.40, 0.50, 0.60, 0.70, 0.80, 0.90, 1.00
            };
            byte[] rStop = new byte[]
            {
                48, 70, 35, 30, 40, 35, 160, 240, 250, 230, 180
            };
            byte[] gStop = new byte[]
            {
                18, 50, 80, 140, 200, 220, 230, 200, 140, 70, 20
            };
            byte[] bStop = new byte[]
            {
                100, 200, 230, 220, 180, 90, 40, 30, 30, 40, 30
            };

            int seg = 0;
            for (int i = 0; i < stops.Length - 1; i++)
            {
                if (u >= stops[i]) seg = i;
            }
            double t0 = stops[seg];
            double t1 = stops[seg + 1];
            double f = (t1 - t0) < 1e-9 ? 0 : (u - t0) / (t1 - t0);
            if (f < 0) f = 0;
            if (f > 1) f = 1;
            red = (byte)Math.Round(rStop[seg] + (rStop[seg + 1] - rStop[seg]) * f);
            green = (byte)Math.Round(gStop[seg] + (gStop[seg + 1] - gStop[seg]) * f);
            blue = (byte)Math.Round(bStop[seg] + (bStop[seg + 1] - bStop[seg]) * f);
        }
    }

    /// <summary>Vertical colour bar matching the depth residual map scale.</summary>
    internal sealed class ColorScalePanel : Panel
    {
        private double halfRangeMm = RollerDemoSettings.ProfileResidualHalfRangeMm;

        public ColorScalePanel()
        {
            DoubleBuffered = true;
            BackColor = Color.FromArgb(28, 30, 34);
            ResizeRedraw = true;
            Paint += OnPaintScale;
        }

        public void SetRange(double halfMm)
        {
            halfRangeMm = halfMm > 0.05 ? halfMm : 0.05;
            Invalidate();
        }

        private void OnPaintScale(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            g.Clear(BackColor);
            g.SetClip(ClientRectangle);

            int barLeft = 6;
            int barWidth = 14;
            int top = 18;
            int bottom = Math.Max(top + 20, Height - 18);
            int barHeight = bottom - top;

            for (int y = 0; y < barHeight; y++)
            {
                // Top = high (+), bottom = low (-)
                double u = 1.0 - (double)y / Math.Max(1, barHeight - 1);
                byte r, gr, b;
                DepthColorMap.Turbo(u, out r, out gr, out b);
                using (Pen pen = new Pen(Color.FromArgb(r, gr, b)))
                {
                    g.DrawLine(pen, barLeft, top + y, barLeft + barWidth, top + y);
                }
            }

            using (Pen border = new Pen(Color.FromArgb(90, 94, 102)))
            using (SolidBrush text = new SolidBrush(Color.FromArgb(200, 205, 214)))
            using (Font font = new Font("Segoe UI", 7.5f))
            {
                g.DrawRectangle(border, barLeft, top, barWidth, barHeight - 1);
                g.DrawString("+" + halfRangeMm.ToString("0.##"), font, text, barLeft + barWidth + 3, top - 2);
                g.DrawString("0", font, text, barLeft + barWidth + 3, top + barHeight / 2 - 6);
                g.DrawString("-" + halfRangeMm.ToString("0.##"), font, text, barLeft + barWidth + 3, bottom - 12);
                g.DrawString("mm", font, text, barLeft + barWidth + 3, bottom + 1);
            }
        }
    }

    /// <summary>ΔZ profile plot with a fixed residual window (true mm variation).</summary>
    internal sealed class ProfilePanel : Panel
    {
        private readonly object gate = new object();
        private double[] xs = new double[0];
        private double[] zs = new double[0];
        private string alongLabel = "mm";
        private string zLabel = "ΔZ mm";
        private double halfRangeMm = RollerDemoSettings.ProfileResidualHalfRangeMm;

        public ProfilePanel()
        {
            DoubleBuffered = true;
            BackColor = Color.FromArgb(18, 20, 24);
            ResizeRedraw = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.UserPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw, true);
            UpdateStyles();
            Paint += OnPaintProfile;
        }

        public void SetProfile(
            double[] nextX, double[] nextZ, string alongAxisLabel, string zAxisLabel, double halfRange)
        {
            lock (gate)
            {
                xs = nextX;
                zs = nextZ;
                alongLabel = alongAxisLabel;
                zLabel = zAxisLabel;
                halfRangeMm = halfRange > 0.05 ? halfRange : 0.05;
            }
            Invalidate();
        }

        private void OnPaintProfile(object sender, PaintEventArgs e)
        {
            double[] localX;
            double[] localZ;
            string xLabel;
            string yLabel;
            double half;
            lock (gate)
            {
                localX = xs;
                localZ = zs;
                xLabel = alongLabel;
                yLabel = zLabel;
                half = halfRangeMm;
            }

            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            g.SetClip(ClientRectangle);

            int left = 48;
            int top = 14;
            int rightPad = 10;
            int bottomPad = 28;
            int plotW = Math.Max(8, ClientSize.Width - left - rightPad);
            int plotH = Math.Max(8, ClientSize.Height - top - bottomPad);
            Rectangle plot = new Rectangle(left, top, plotW, plotH);

            using (Pen axisPen = new Pen(Color.FromArgb(70, 74, 82)))
            using (Pen gridPen = new Pen(Color.FromArgb(42, 46, 52)))
            using (Pen zeroPen = new Pen(Color.FromArgb(90, 120, 90), 1f))
            using (Pen linePen = new Pen(Color.FromArgb(80, 200, 255), 1.6f))
            using (SolidBrush textBrush = new SolidBrush(Color.FromArgb(180, 186, 196)))
            using (Font font = new Font("Segoe UI", 8f))
            {
                g.DrawRectangle(axisPen, plot);
                if (localX == null || localX.Length < 2)
                {
                    g.DrawString("Waiting for a depth frame…", font, textBrush, plot.Left + 8, plot.Top + 8);
                    return;
                }

                double xMin = double.PositiveInfinity;
                double xMax = double.NegativeInfinity;
                int valid = 0;
                for (int i = 0; i < localX.Length; i++)
                {
                    if (double.IsNaN(localZ[i])) continue;
                    valid++;
                    if (localX[i] < xMin) xMin = localX[i];
                    if (localX[i] > xMax) xMax = localX[i];
                }
                if (valid < 2 || xMax <= xMin)
                {
                    g.DrawString("No valid height samples.", font, textBrush, plot.Left + 8, plot.Top + 8);
                    return;
                }

                double zMin = -half;
                double zMax = half;

                for (int i = 0; i <= 4; i++)
                {
                    float y = plot.Top + plot.Height * i / 4f;
                    g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
                    double z = zMax - (zMax - zMin) * i / 4.0;
                    string zText = half < 1.0 ? z.ToString("0.00") : z.ToString("0.0");
                    g.DrawString(zText, font, textBrush, 4, y - 6);
                }
                float zeroY = plot.Bottom - (float)((0 - zMin) / (zMax - zMin) * plot.Height);
                g.DrawLine(zeroPen, plot.Left, zeroY, plot.Right, zeroY);
                g.DrawString(yLabel, font, textBrush, 4, 0);

                string footer = xLabel + "  " + xMin.ToString("0") + " … " + xMax.ToString("0")
                    + "   " + valid + "/" + localX.Length;
                SizeF footerSize = g.MeasureString(footer, font);
                float footerX = plot.Left;
                if (footerX + footerSize.Width > ClientSize.Width - 4)
                {
                    footer = xLabel + "  " + valid + "/" + localX.Length;
                }
                g.DrawString(footer, font, textBrush, plot.Left, plot.Bottom + 6);

                // Clip the polyline to the plot rectangle so it cannot spill.
                System.Drawing.Region oldClip = g.Clip;
                g.SetClip(plot);
                PointF? previous = null;
                for (int i = 0; i < localX.Length; i++)
                {
                    if (double.IsNaN(localZ[i]))
                    {
                        previous = null;
                        continue;
                    }
                    double zDraw = localZ[i];
                    if (zDraw < zMin) zDraw = zMin;
                    if (zDraw > zMax) zDraw = zMax;
                    float px = plot.Left + (float)((localX[i] - xMin) / (xMax - xMin) * (plot.Width - 1));
                    float py = plot.Bottom - (float)((zDraw - zMin) / (zMax - zMin) * (plot.Height - 1));
                    PointF point = new PointF(px, py);
                    if (previous.HasValue)
                    {
                        g.DrawLine(linePen, previous.Value, point);
                    }
                    previous = point;
                }
                g.Clip = oldClip;
            }
        }
    }
}
