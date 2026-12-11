// Live view for the SICK Ruler3000.
//
// This is C# because the camera SDK on this PC is a Windows .NET library.
// The window shows the camera before you save anything. Change the numbers
// on the right, press Apply, and the stream restarts with those values.
// Press R to start recording, move the object through the laser, press R
// again to save the whole pass. With the sensor box ticked, the photoelectric
// input starts and stops that save, so Record is not required. With the
// encoder box ticked, each row waits for an encoder pulse. The point cloud
// is written only when its box is ticked.
//
// C# 5, so the .NET Framework compiler can build it.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Sick.GenIStream;

namespace SickRulerScripts
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs tea)
            {
                LiveLog.Write(tea.Exception.ToString());
                MessageBox.Show(tea.Exception.Message, "Ruler live view");
            };
            string cameraIp = args.Length > 0 ? args[0] : "";
            Application.Run(new LiveViewForm(cameraIp));
        }
    }

    internal static class LiveLog
    {
        public static void Write(string message)
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "live_view.log");
                File.AppendAllText(
                    path,
                    DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message + Environment.NewLine);
            }
            catch (IOException)
            {
            }
        }
    }

    internal sealed class LiveViewForm : Form
    {
        private readonly object gate = new object();
        private readonly string capturesDirectory;
        private readonly string producerFile;
        private readonly string cameraIp;

        private ICamera camera;
        private FrameGrabber grabber;
        private Thread grabThread;
        private volatile bool run;
        private volatile bool closing;
        private volatile bool saveNext;
        private volatile bool recording;
        private volatile bool recordStopRequested;
        private readonly object recordGate = new object();
        private readonly List<ushort[]> recordRange = new List<ushort[]>();
        private readonly List<byte[]> recordReflectance = new List<byte[]>();
        private readonly List<IFrame> recordFrames = new List<IFrame>();
        private int recordWidth;
        private int recordRows;
        private DateTime recordStarted;
        private double recordZMin;
        private double recordZMax;
        private double recordZScale;
        private double recordZOffset;
        private string lastExportNote;
        private int framesShown;
        private DateTime fpsStamp;
        private int captureSerial;

        private Label cameraLabel;
        private Label statusLabel;
        private PictureBox rangeBox;
        private PictureBox reflectanceBox;
        private NumericUpDown exposureBox;
        private NumericUpDown laserBox;
        private NumericUpDown lineRateBox;
        private NumericUpDown linesBox;
        private NumericUpDown thresholdBox;
        private NumericUpDown dividerBox;
        private NumericUpDown mmPerRowBox;
        private NumericUpDown roiXBox;
        private NumericUpDown roiWidthBox;
        private NumericUpDown roiYBox;
        private NumericUpDown roiHeightBox;
        private Button applyButton;
        private Button captureButton;
        private CheckBox frameTriggerBox;
        private CheckBox encoderBox;
        private CheckBox encoderAOnlyBox;
        private CheckBox pointCloudBox;
        private volatile bool useFrameTrigger;
        private volatile bool useEncoder;
        private volatile bool useEncoderAOnly;
        private volatile bool savePointCloud;
        private bool recordWantsCloud;
        private volatile bool sensorWasHigh;
        private volatile bool sensorRun;
        private Thread sensorThread;
        private double recordColumnPitch = 0.077781476;
        private double recordXOrigin;
        private double recordMmPerRow = 0.228;
        private ulong recordLastTimestamp;
        private bool recordHaveTimestamp;
        private DateTime stopRequestedAt;
        private double configuredMmPerRow = 0.228;
        private bool roiDragging;
        private Point roiDragStart;
        private bool roiHasSelection;
        private float roiLeftFrac;
        private float roiTopFrac;
        private float roiRightFrac;
        private float roiBottomFrac;
        private readonly object cropGate = new object();
        private bool cropActive;
        private float cropLeft;
        private float cropTop;
        private float cropRight = 1f;
        private float cropBottom = 1f;
        private decimal shownRoiX;
        private decimal shownRoiWidth = 2560m;

        public LiveViewForm(string cameraIp)
        {
            this.cameraIp = cameraIp == null ? "" : cameraIp.Trim();
            capturesDirectory = Path.GetFullPath(Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory, "..", "captures"));
            producerFile = Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory, "SICKGigEVisionTL.cti");

            Text = "Ruler live view";
            KeyPreview = true;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1180, 940);
            MinimumSize = new Size(900, 820);
            Font = new Font("Segoe UI", 10f);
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
            StopLive();
            if (camera != null)
            {
                camera.Dispose();
                camera = null;
            }
            base.OnFormClosing(e);
        }

        private void BuildLayout()
        {
            TableLayoutPanel outer = new TableLayoutPanel();
            outer.Dock = DockStyle.Fill;
            outer.ColumnCount = 1;
            outer.RowCount = 2;
            outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            outer.RowStyles.Add(new RowStyle(SizeType.Absolute, 88f));

            TableLayoutPanel main = new TableLayoutPanel();
            main.Dock = DockStyle.Fill;
            main.ColumnCount = 2;
            main.RowCount = 1;
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 320f));

            TableLayoutPanel images = new TableLayoutPanel();
            images.Dock = DockStyle.Fill;
            images.ColumnCount = 1;
            images.RowCount = 2;
            images.Padding = new Padding(8);
            images.RowStyles.Add(new RowStyle(SizeType.Percent, 55f));
            images.RowStyles.Add(new RowStyle(SizeType.Percent, 45f));
            images.Controls.Add(MakeView("Range    drag a box to crop across the belt", out rangeBox), 0, 0);
            images.Controls.Add(MakeView("Reflectance    how bright the laser return is", out reflectanceBox), 0, 1);
            rangeBox.Cursor = Cursors.Cross;
            rangeBox.MouseDown += OnRoiMouseDown;
            rangeBox.MouseMove += OnRoiMouseMove;
            rangeBox.MouseUp += OnRoiMouseUp;
            rangeBox.Paint += OnRoiPaint;

            Panel side = BuildSidePanel();
            main.Controls.Add(images, 0, 0);
            main.Controls.Add(side, 1, 0);

            statusLabel = new Label();
            statusLabel.Dock = DockStyle.Fill;
            statusLabel.Padding = new Padding(12, 8, 12, 8);
            statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            statusLabel.Text = "Starting...";

            outer.Controls.Add(main, 0, 0);
            outer.Controls.Add(statusLabel, 0, 1);
            Controls.Add(outer);
        }

        private static GroupBox MakeView(string title, out PictureBox box)
        {
            GroupBox group = new GroupBox();
            group.Text = title;
            group.Dock = DockStyle.Fill;
            group.Padding = new Padding(8);
            box = new PictureBox();
            box.Dock = DockStyle.Fill;
            box.BackColor = Color.Black;
            box.SizeMode = PictureBoxSizeMode.Zoom;
            group.Controls.Add(box);
            return group;
        }

        private Panel BuildSidePanel()
        {
            Panel side = new Panel();
            side.Dock = DockStyle.Fill;
            side.AutoScroll = true;
            side.AutoScrollMinSize = new Size(0, 1100);
            side.Padding = new Padding(12, 8, 12, 8);

            cameraLabel = new Label();
            cameraLabel.AutoSize = false;
            cameraLabel.Location = new Point(8, 8);
            cameraLabel.Size = new Size(290, 44);
            cameraLabel.Text = "Not connected";

            Label help = new Label();
            help.AutoSize = false;
            help.Location = new Point(8, 52);
            help.Size = new Size(290, 80);
            help.ForeColor = Color.DimGray;
            help.Text = "Pulses per profile is the camera's encoder divider. 1 keeps every encoder count, so the mould looks long. "
                        + "Try 8, press Apply, and raise it if the mould is still too long. "
                        + "That value is stored on the camera with the other trigger settings.";

            dividerBox = AddNumber(side, "Pulses per profile", 140, 1m, 64m, 1m, 0);
            exposureBox = AddNumber(side, "Exposure (microseconds)", 200, 10m, 50000m, 10m, 0);
            laserBox = AddNumber(side, "Laser power (percent)", 260, 0m, 100m, 5m, 0);
            lineRateBox = AddNumber(side, "Line rate (profiles per second)", 320, 1m, 20000m, 50m, 0);
            linesBox = AddNumber(side, "Height (profiles per frame)", 380, 10m, 5000m, 10m, 0);
            thresholdBox = AddNumber(side, "Detection threshold", 440, 0m, 4095m, 1m, 0);
            mmPerRowBox = AddNumber(side, "mm per encoder count", 500, 0.001m, 10m, 0.001m, 3);

            Label roiHelp = new Label();
            roiHelp.AutoSize = false;
            roiHelp.Location = new Point(8, 560);
            roiHelp.Size = new Size(290, 48);
            roiHelp.ForeColor = Color.DimGray;
            roiHelp.Text = "Drag a box around the mould. The picture crops to that box and the bars keep their shape. Show full image clears it.";

            roiXBox = AddNumberAt(side, "X offset", 8, 612, 140, 0m, 2560m, 1m, 0);
            roiWidthBox = AddNumberAt(side, "Width", 156, 612, 140, 1m, 2560m, 1m, 0);
            roiYBox = AddNumberAt(side, "Y offset", 8, 668, 140, 0m, 832m, 1m, 0);
            roiHeightBox = AddNumberAt(side, "Window height", 156, 668, 140, 1m, 832m, 1m, 0);

            Button fullSensorButton = new Button();
            fullSensorButton.Text = "Show full image";
            fullSensorButton.Location = new Point(8, 724);
            fullSensorButton.Size = new Size(290, 32);
            fullSensorButton.Click += OnFullSensorClick;

            frameTriggerBox = new CheckBox();
            frameTriggerBox.Text = "Photoelectric sensor starts and stops the save";
            frameTriggerBox.Location = new Point(8, 764);
            frameTriggerBox.Size = new Size(290, 36);
            frameTriggerBox.Enabled = false;

            encoderBox = new CheckBox();
            encoderBox.Text = "Encoder advances each row";
            encoderBox.Location = new Point(8, 804);
            encoderBox.Size = new Size(290, 28);
            encoderBox.Enabled = false;
            encoderBox.CheckedChanged += OnEncoderChecked;

            // A-only: SingleChannel needs EncoderOutputMode Motion. Use when B
            // is unwired / stuck LOW (watch_encoder shows A toggling, B always LOW).
            encoderAOnlyBox = new CheckBox();
            encoderAOnlyBox.Text = "A-only encoder (ignore B)";
            encoderAOnlyBox.Location = new Point(24, 832);
            encoderAOnlyBox.Size = new Size(274, 28);
            encoderAOnlyBox.Enabled = false;
            encoderAOnlyBox.Checked = true;

            pointCloudBox = new CheckBox();
            pointCloudBox.Text = "Save point cloud";
            pointCloudBox.Location = new Point(8, 864);
            pointCloudBox.Size = new Size(290, 28);
            pointCloudBox.CheckedChanged += OnPointCloudChecked;

            applyButton = new Button();
            applyButton.Text = "Apply";
            applyButton.Location = new Point(8, 900);
            applyButton.Size = new Size(290, 36);
            applyButton.Enabled = false;
            applyButton.Click += OnApplyClick;

            captureButton = new Button();
            captureButton.Text = "Record (R)";
            captureButton.Location = new Point(8, 944);
            captureButton.Size = new Size(290, 36);
            captureButton.Enabled = false;
            captureButton.Click += OnCaptureClick;

            side.Controls.Add(cameraLabel);
            side.Controls.Add(help);
            side.Controls.Add(roiHelp);
            side.Controls.Add(fullSensorButton);
            side.Controls.Add(frameTriggerBox);
            side.Controls.Add(encoderBox);
            side.Controls.Add(encoderAOnlyBox);
            side.Controls.Add(pointCloudBox);
            side.Controls.Add(applyButton);
            side.Controls.Add(captureButton);
            AcceptButton = applyButton;
            return side;
        }

        private NumericUpDown AddNumber(
            Panel side, string caption, int top, decimal min, decimal max, decimal step, int decimals)
        {
            Label label = new Label();
            label.AutoSize = true;
            label.Location = new Point(8, top);
            label.Text = caption;

            NumericUpDown box = new NumericUpDown();
            box.Location = new Point(8, top + 22);
            box.Size = new Size(290, 28);
            box.Minimum = min;
            box.Maximum = max;
            box.Increment = step;
            box.DecimalPlaces = decimals;
            box.ThousandsSeparator = false;
            box.Enabled = false;

            side.Controls.Add(label);
            side.Controls.Add(box);
            return box;
        }

        private NumericUpDown AddNumberAt(
            Panel side, string caption, int left, int top, int width,
            decimal min, decimal max, decimal step, int decimals)
        {
            Label label = new Label();
            label.AutoSize = true;
            label.Location = new Point(left, top);
            label.Text = caption;

            NumericUpDown box = new NumericUpDown();
            box.Location = new Point(left, top + 22);
            box.Size = new Size(width, 28);
            box.Minimum = min;
            box.Maximum = max;
            box.Increment = step;
            box.DecimalPlaces = decimals;
            box.ThousandsSeparator = false;
            box.Enabled = false;

            side.Controls.Add(label);
            side.Controls.Add(box);
            return box;
        }

        private void ConnectWorker()
        {
            try
            {
                LiveLog.Write("Scanning");
                CameraDiscovery discovery = CameraDiscovery.CreateFromProducerFile(producerFile);
                DiscoveredCameraList found = discovery.ScanForCameras(TimeSpan.FromMilliseconds(2000));
                if (found.Count == 0)
                {
                    throw new InvalidOperationException(
                        "No SICK camera found. Check power and the GigE cable.");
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
                LiveLog.Write("Connecting to " + info.Model + " at " + info.IpAddress
                              + (cameraIp.Length > 0 ? (" (requested " + cameraIp + ")") : ""));
                if (cameraIp.Length > 0
                    && string.Format("{0}", info.IpAddress) != cameraIp)
                {
                    LiveLog.Write("Requested IP not in scan; connecting directly to " + cameraIp);
                    camera = discovery.ConnectTo(System.Net.IPAddress.Parse(cameraIp));
                }
                else
                {
                    camera = discovery.ConnectTo(info);
                }
                ConfigureCamera();
                if (closing)
                {
                    return;
                }

                string modelName = camera.GetModel();
                string shownIp = cameraIp.Length > 0
                    ? cameraIp
                    : string.Format("{0}", info.IpAddress);
                string caption = modelName + "    " + shownIp;
                BeginInvoke(new Action(delegate
                {
                    cameraLabel.Text = caption;
                    Text = "Ruler live view  —  " + modelName;
                    LoadControlLimits();
                    applyButton.Enabled = true;
                    captureButton.Enabled = true;
                    frameTriggerBox.Enabled = true;
                    encoderBox.Enabled = true;
                    encoderAOnlyBox.Enabled = encoderBox.Checked;
                    lineRateBox.Enabled = !encoderBox.Checked;
                    SetStatus("Encoder on (0.228 mm/count, 1 pulse/row). Press R to record while the belt moves.");
                }));
                StartLive();
            }
            catch (Exception ex)
            {
                LiveLog.Write(ex.ToString());
                if (!closing && IsHandleCreated)
                {
                    BeginInvoke(new Action(delegate
                    {
                        SetStatus(ex.Message);
                        MessageBox.Show(this, ex.Message, "Ruler live view");
                    }));
                }
            }
        }

        private void OnEncoderChecked(object sender, EventArgs e)
        {
            lineRateBox.Enabled = !encoderBox.Checked && camera != null;
            if (encoderAOnlyBox != null)
            {
                encoderAOnlyBox.Enabled = encoderBox.Checked && camera != null;
            }
        }

        /// <summary>
        /// FourPhase needs A and B. SingleChannel counts A edges only, but the
        /// camera only exposes it when EncoderOutputMode is Motion.
        /// </summary>
        private static void ApplyEncoderChannelMode(CameraParameters parameters, bool aOnly)
        {
            if (aOnly)
            {
                parameters.EncoderOutputMode.Set(EncoderOutputMode.MOTION);
                parameters.EncoderMode.Set(EncoderMode.SINGLE_CHANNEL);
            }
            else
            {
                parameters.EncoderMode.Set(EncoderMode.FOUR_PHASE);
                parameters.EncoderOutputMode.Set(EncoderOutputMode.POSITION_UP);
            }
        }

        private void OnPointCloudChecked(object sender, EventArgs e)
        {
            savePointCloud = pointCloudBox.Checked;
        }

        private void ConfigureCamera()
        {
            try
            {
                IUserSet saved = camera.OpenUserSet(UserSetId.USER_SET_2);
                if (saved.Exists())
                {
                    saved.Load();
                    LiveLog.Write("Loaded User Set 2");
                }
            }
            catch (Exception ex)
            {
                LiveLog.Write("User Set 2 was not loaded: " + ex.Message);
            }

            camera.WithRegisterStreaming(delegate(CameraParameters parameters)
            {
                parameters.DeviceScanType.Set(DeviceScanType.LINESCAN_3D);
                parameters.AcquisitionMode.Set(AcquisitionMode.CONTINUOUS);
                parameters.ChunkModeActive.Set(true);

                // User Set 2 often leaves a short Region 1 (e.g. 300 rows). Stream Setup
                // 2D still shows the laser on the full sensor, but 3D range stays black
                // when the laser line sits outside that window. Open the full imager first.
                var sensor = parameters.Region(RegionId.REGION_1);
                sensor.OffsetX.Set(sensor.OffsetX.GetMin());
                sensor.OffsetY.Set(sensor.OffsetY.GetMin());
            });
            camera.WithRegisterStreaming(delegate(CameraParameters parameters)
            {
                var sensor = parameters.Region(RegionId.REGION_1);
                sensor.Width.Set(sensor.Width.GetMax());
                sensor.Height.Set(sensor.Height.GetMax());
                sensor.ExposureTime.Set(100f);

                var extraction = parameters.Region(RegionId.SCAN_3D_EXTRACTION_1);
                extraction.Height.Set(100);
                extraction.Component(ComponentId.RANGE).PixelFormat.Set(
                    Sick.GenIStream.PixelFormat.COORD_3D_C16);
                extraction.Component(ComponentId.REFLECTANCE).ComponentEnable.Set(true);

                parameters.Scan3dExtraction(Scan3dExtractionId.SCAN_3D_EXTRACTION_1)
                    .DetectionThreshold.Set(20);

                // Encoder on by default for the Omron 1000 P/R / 228 mm roller.
                // Line rate is unused while LINE_START is encoder-triggered.
                // Omron E6B2 HTL (NPN) needs Line24V, not the factory RS422 default.
                parameters.Line(LineId.ENCODER_A_INPUT).LineFormat.Set(LineFormat.LINE_24V);
                parameters.Line(LineId.ENCODER_B_INPUT).LineFormat.Set(LineFormat.LINE_24V);
                // Default A-only: roller demo often has only channel A switching.
                ApplyEncoderChannelMode(parameters, true);
                parameters.EncoderDivider.Set(1);
                parameters.EncoderResolution.Set(0.228f);
                var lineTrigger = parameters.Trigger(TriggerId.LINE_START);
                lineTrigger.TriggerSource.Set(TriggerSource.ENCODER);
                lineTrigger.TriggerMode.Set(TriggerMode.ON);
                parameters.Trigger(TriggerId.FRAME_START).TriggerMode.Set(TriggerMode.OFF);

                if (camera.GetModel().StartsWith("Ruler"))
                {
                    parameters.Scan3dExtraction(Scan3dExtractionId.SCAN_3D_EXTRACTION_1)
                        .Scan3dOutputMode.Set(Scan3dOutputMode.RECTIFIED_C);
                }

                parameters.LaserPower.Set(100);
            });
            useEncoder = true;
            useEncoderAOnly = true;
        }

        private void LoadControlLimits()
        {
            CameraParameters parameters = camera.GetCameraParameters();
            var sensor = parameters.Region(RegionId.REGION_1);
            var extraction = parameters.Region(RegionId.SCAN_3D_EXTRACTION_1);
            var scan = parameters.Scan3dExtraction(Scan3dExtractionId.SCAN_3D_EXTRACTION_1);

            SetRange(exposureBox, (decimal)sensor.ExposureTime.GetMin(),
                (decimal)sensor.ExposureTime.GetMax(), (decimal)sensor.ExposureTime.Get());
            SetRange(laserBox, parameters.LaserPower.GetMin(),
                parameters.LaserPower.GetMax(), parameters.LaserPower.Get());
            SetRange(lineRateBox, (decimal)parameters.AcquisitionLineRate.GetMin(),
                (decimal)parameters.MaxLineRate.Get(), (decimal)parameters.AcquisitionLineRate.Get());
            SetRange(linesBox, extraction.Height.GetMin(),
                extraction.Height.GetMax(), extraction.Height.Get());
            SetRange(thresholdBox, scan.DetectionThreshold.GetMin(),
                scan.DetectionThreshold.GetMax(), scan.DetectionThreshold.Get());
            SetRange(dividerBox, parameters.EncoderDivider.GetMin(),
                parameters.EncoderDivider.GetMax(), parameters.EncoderDivider.Get());
            LoadSensorWindow(sensor);
            decimal mm = (decimal)parameters.EncoderResolution.Get();
            // 1 mm per count is the unset factory default. For the Omron E6B2
            // 1000 P/R on the 228 mm roller use 0.228 mm per count.
            if (mm < 0.001m || mm >= 0.5m)
            {
                mm = 0.228m;
            }
            if (mm > 10m)
            {
                mm = 10m;
            }
            mmPerRowBox.Value = mm;
            mmPerRowBox.Enabled = true;
            configuredMmPerRow = (double)mm * (double)dividerBox.Value;
            encoderBox.Checked = true;
            encoderAOnlyBox.Checked = true;
            encoderAOnlyBox.Enabled = true;
        }

        private void LoadSensorWindow(RegionParameters sensor)
        {
            uint xInc = IncrementOrOne(sensor.OffsetX.GetIncrement());
            uint yInc = IncrementOrOne(sensor.OffsetY.GetIncrement());
            uint widthInc = IncrementOrOne(sensor.Width.GetIncrement());
            uint heightInc = IncrementOrOne(sensor.Height.GetIncrement());
            uint sensorWidth = sensor.Width.GetMax() + sensor.OffsetX.Get();
            uint sensorHeight = sensor.Height.GetMax() + sensor.OffsetY.Get();
            uint minWidth = sensor.Width.GetMin();
            uint minHeight = sensor.Height.GetMin();
            if (sensorWidth < minWidth)
            {
                sensorWidth = minWidth;
            }
            if (sensorHeight < minHeight)
            {
                sensorHeight = minHeight;
            }

            SetRange(roiXBox, sensor.OffsetX.GetMin(), sensorWidth - minWidth, sensor.OffsetX.Get());
            SetRange(roiWidthBox, minWidth, sensorWidth, sensor.Width.Get());
            SetRange(roiYBox, sensor.OffsetY.GetMin(), sensorHeight - minHeight, sensor.OffsetY.Get());
            SetRange(roiHeightBox, minHeight, sensorHeight, sensor.Height.Get());
            roiXBox.Increment = xInc;
            roiYBox.Increment = yInc;
            roiWidthBox.Increment = widthInc;
            roiHeightBox.Increment = heightInc;
            shownRoiX = sensor.OffsetX.Get();
            shownRoiWidth = sensor.Width.Get();
        }

        private void ApplySensorWindow(uint x, uint y, uint width, uint height)
        {
            camera.WithRegisterStreaming(delegate(CameraParameters parameters)
            {
                var sensor = parameters.Region(RegionId.REGION_1);
                sensor.OffsetX.Set(sensor.OffsetX.GetMin());
                sensor.OffsetY.Set(sensor.OffsetY.GetMin());
            });
            camera.WithRegisterStreaming(delegate(CameraParameters parameters)
            {
                var sensor = parameters.Region(RegionId.REGION_1);
                uint widthInc = IncrementOrOne(sensor.Width.GetIncrement());
                uint heightInc = IncrementOrOne(sensor.Height.GetIncrement());
                width = Snap(width, sensor.Width.GetMin(), sensor.Width.GetMax(), widthInc);
                height = Snap(height, sensor.Height.GetMin(), sensor.Height.GetMax(), heightInc);
                sensor.Width.Set(width);
                sensor.Height.Set(height);
            });
            camera.WithRegisterStreaming(delegate(CameraParameters parameters)
            {
                var sensor = parameters.Region(RegionId.REGION_1);
                uint xInc = IncrementOrOne(sensor.OffsetX.GetIncrement());
                uint yInc = IncrementOrOne(sensor.OffsetY.GetIncrement());
                x = Snap(x, sensor.OffsetX.GetMin(), sensor.OffsetX.GetMax(), xInc);
                y = Snap(y, sensor.OffsetY.GetMin(), sensor.OffsetY.GetMax(), yInc);
                sensor.OffsetX.Set(x);
                sensor.OffsetY.Set(y);
            });
        }

        private static uint IncrementOrOne(uint increment)
        {
            return increment == 0 ? 1u : increment;
        }

        private static uint Snap(uint value, uint min, uint max, uint increment)
        {
            if (value < min)
            {
                value = min;
            }
            if (value > max)
            {
                value = max;
            }
            if (increment > 1 && value >= min)
            {
                uint steps = (value - min) / increment;
                value = min + (steps * increment);
            }
            if (value < min)
            {
                value = min;
            }
            return value;
        }

        private static void SetRange(NumericUpDown box, decimal min, decimal max, decimal value)
        {
            if (max < min)
            {
                max = min;
            }
            if (value < min)
            {
                value = min;
            }
            if (value > max)
            {
                value = max;
            }

            box.Minimum = min;
            box.Maximum = max;
            box.Value = value;
            box.Enabled = true;
        }

        private void OnApplyClick(object sender, EventArgs e)
        {
            if (recording)
            {
                SetStatus("Press R to finish the recording before changing settings.");
                return;
            }

            decimal exposure = exposureBox.Value;
            decimal laser = laserBox.Value;
            decimal lineRate = lineRateBox.Value;
            decimal lines = linesBox.Value;
            decimal threshold = thresholdBox.Value;
            bool frameTrigger = frameTriggerBox.Checked;
            bool encoder = encoderBox.Checked;
            bool encoderAOnly = encoderAOnlyBox.Checked;
            decimal divider = dividerBox.Value;
            decimal mmPerCount = mmPerRowBox.Value;
            decimal roiX = roiXBox.Value;
            decimal roiWidth = roiWidthBox.Value;
            decimal roiY = roiYBox.Value;
            decimal roiHeight = roiHeightBox.Value;
            applyButton.Enabled = false;
            captureButton.Enabled = false;
            SetStatus("Applying settings and restarting the live image...");
            ThreadPool.QueueUserWorkItem(delegate
            {
                ApplyWorker(
                    exposure, laser, lineRate, lines, threshold, frameTrigger, encoder, encoderAOnly,
                    divider, mmPerCount, roiX, roiWidth, roiY, roiHeight);
            });
        }

        private void ApplyWorker(
            decimal exposure, decimal laser, decimal lineRate, decimal lines, decimal threshold,
            bool frameTrigger, bool encoder, bool encoderAOnly, decimal divider, decimal mmPerCount,
            decimal roiX, decimal roiWidth, decimal roiY, decimal roiHeight)
        {
            try
            {
                StopLive();
                ApplySensorWindow((uint)roiX, (uint)roiY, (uint)roiWidth, (uint)roiHeight);
                camera.WithRegisterStreaming(delegate(CameraParameters parameters)
                {
                    parameters.Region(RegionId.REGION_1).ExposureTime.Set((float)exposure);
                    parameters.Region(RegionId.SCAN_3D_EXTRACTION_1).Height.Set((uint)lines);
                    parameters.Scan3dExtraction(Scan3dExtractionId.SCAN_3D_EXTRACTION_1)
                        .DetectionThreshold.Set((uint)threshold);
                    parameters.LaserPower.Set((uint)laser);

                    var lineTrigger = parameters.Trigger(TriggerId.LINE_START);
                    lineTrigger.TriggerMode.Set(TriggerMode.OFF);
                    if (encoder)
                    {
                        parameters.Line(LineId.ENCODER_A_INPUT).LineFormat.Set(LineFormat.LINE_24V);
                        parameters.Line(LineId.ENCODER_B_INPUT).LineFormat.Set(LineFormat.LINE_24V);
                        ApplyEncoderChannelMode(parameters, encoderAOnly);
                        parameters.EncoderDivider.Set((uint)divider);
                        parameters.EncoderResolution.Set((float)mmPerCount);
                        lineTrigger.TriggerSource.Set(TriggerSource.ENCODER);
                        lineTrigger.TriggerMode.Set(TriggerMode.ON);
                    }

                    var frameTriggerNode = parameters.Trigger(TriggerId.FRAME_START);
                    frameTriggerNode.TriggerMode.Set(TriggerMode.OFF);
                    if (frameTrigger)
                    {
                        frameTriggerNode.TriggerSource.Set(TriggerSource.FRAME_TRIGGER_INPUT);
                        frameTriggerNode.TriggerActivation.Set(TriggerActivation.LEVEL_HIGH);
                        frameTriggerNode.TriggerMode.Set(TriggerMode.ON);
                        // Complete keeps filling Height through a short low, so the next mould
                        // joins this frame. Immediate ends the frame when pin 10 drops.
                        parameters.AcquisitionStopMode.Set(AcquisitionStopMode.IMMEDIATE);
                    }
                    else
                    {
                        parameters.AcquisitionStopMode.Set(AcquisitionStopMode.COMPLETE);
                    }
                });
                useFrameTrigger = frameTrigger;
                useEncoder = encoder;
                useEncoderAOnly = encoder && encoderAOnly;
                configuredMmPerRow = (double)mmPerCount * (double)divider;
                sensorWasHigh = false;

                float appliedRate = 0f;
                float maxRate = 0f;
                if (!encoder)
                {
                    camera.WithRegisterStreaming(delegate(CameraParameters parameters)
                    {
                        maxRate = parameters.MaxLineRate.Get();
                        float minRate = parameters.AcquisitionLineRate.GetMin();
                        float rate = (float)lineRate;
                        if (rate > maxRate)
                        {
                            rate = maxRate;
                        }
                        if (rate < minRate)
                        {
                            rate = minRate;
                        }
                        parameters.AcquisitionLineRate.Set(rate);
                        appliedRate = parameters.AcquisitionLineRate.Get();
                    });
                }

                LiveLog.Write("Applied exposure " + exposure
                              + " laser " + laser
                              + " rate " + appliedRate
                              + " lines " + lines
                              + " threshold " + threshold
                              + " encoder " + encoder
                              + " aOnly " + encoderAOnly
                              + " divider " + divider
                              + " mm " + mmPerCount
                              + " sensor " + frameTrigger
                              + " roi " + roiX + "," + roiY + " " + roiWidth + "x" + roiHeight);
                var sensorNow = camera.GetCameraParameters().Region(RegionId.REGION_1);
                decimal shownX = sensorNow.OffsetX.Get();
                decimal shownY = sensorNow.OffsetY.Get();
                decimal shownWidth = sensorNow.Width.Get();
                decimal shownHeight = sensorNow.Height.Get();
                float shownRate = appliedRate;
                float shownMax = maxRate;
                string appliedStatus = DescribeMode(
                    frameTrigger, encoder, encoderAOnly, shownRate, shownMax);
                BeginInvoke(new Action(delegate
                {
                    if (!encoder)
                    {
                        lineRateBox.Value = ClampToBox(lineRateBox, (decimal)shownRate);
                    }
                    lineRateBox.Enabled = !encoder;
                    roiXBox.Value = ClampToBox(roiXBox, shownX);
                    roiYBox.Value = ClampToBox(roiYBox, shownY);
                    roiWidthBox.Value = ClampToBox(roiWidthBox, shownWidth);
                    roiHeightBox.Value = ClampToBox(roiHeightBox, shownHeight);
                    shownRoiX = shownX;
                    shownRoiWidth = shownWidth;
                    roiHasSelection = false;
                    rangeBox.Invalidate();
                    SetStatus(appliedStatus);
                    applyButton.Enabled = true;
                    captureButton.Enabled = true;
                    frameTriggerBox.Enabled = true;
                    encoderBox.Enabled = true;
                }));
                StartLive();
            }
            catch (Exception ex)
            {
                LiveLog.Write(ex.ToString());
                try
                {
                    StartLive();
                }
                catch (Exception restartEx)
                {
                    LiveLog.Write(restartEx.ToString());
                }

                if (!closing && IsHandleCreated)
                {
                    BeginInvoke(new Action(delegate
                    {
                        applyButton.Enabled = true;
                        captureButton.Enabled = true;
                        frameTriggerBox.Enabled = true;
                        encoderBox.Enabled = true;
                        lineRateBox.Enabled = !encoderBox.Checked;
                        SetStatus(ex.Message);
                        MessageBox.Show(this, ex.Message, "Could not apply settings");
                    }));
                }
            }
        }

        private static string DescribeMode(
            bool frameTrigger, bool encoder, bool encoderAOnly, float rate, float maxRate)
        {
            string aOnlyNote = encoderAOnly ? " A-only (SingleChannel)." : " A+B quadrature.";
            if (frameTrigger && encoder)
            {
                return "Sensor and encoder are on." + aOnlyNote
                       + " A low on pin 10 ends the frame, including a 100 ms gap. "
                       + "Record is not required. Leave Height at 2000.";
            }
            if (frameTrigger)
            {
                return "Sensor mode. Recording starts when pin 10 goes high and saves when it goes low. "
                       + "Record is not required. Line rate " + rate.ToString("0.##")
                       + " Hz (camera max " + maxRate.ToString("0.##") + " Hz).";
            }
            if (encoder)
            {
                return "Encoder on." + aOnlyNote
                       + " Press R to record. Each row is one encoder pulse. Line rate is not used.";
            }
            return "Live. Press R, move the object through the laser, press R again to save. "
                   + "Line rate " + rate.ToString("0.##")
                   + " Hz (camera max " + maxRate.ToString("0.##") + " Hz).";
        }

        private static decimal ClampToBox(NumericUpDown box, decimal value)
        {
            if (value < box.Minimum)
            {
                return box.Minimum;
            }
            if (value > box.Maximum)
            {
                return box.Maximum;
            }
            return value;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.R && captureButton.Enabled)
            {
                ToggleRecord();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void OnCaptureClick(object sender, EventArgs e)
        {
            ToggleRecord();
        }

        private void ToggleRecord()
        {
            if (!recording)
            {
                lock (recordGate)
                {
                    ClearRecordingBuffers();
                }
                recordStarted = DateTime.UtcNow;
                recordStopRequested = false;
                recordMmPerRow = configuredMmPerRow;
                recordWantsCloud = savePointCloud;
                recording = true;
                captureButton.Text = "Stop and save (R)";
                SetStatus("RECORDING. Move the object through the laser. Press R again to save.");
                LiveLog.Write("Recording started");
                return;
            }

            recording = false;
            recordStopRequested = true;
            SetStatus("Saving the recording...");
        }

        private void SensorLoop()
        {
            while (sensorRun)
            {
                if (useFrameTrigger && camera != null)
                {
                    bool high;
                    try
                    {
                        high = camera.GetCameraParameters().Line(LineId.FRAME_TRIGGER_INPUT).LineStatus.Get();
                    }
                    catch (Exception)
                    {
                        high = sensorWasHigh;
                    }

                    if (high)
                    {
                        if (!sensorWasHigh && !recording && !recordStopRequested)
                        {
                            lock (recordGate)
                            {
                                ClearRecordingBuffers();
                            }
                            recordStarted = DateTime.UtcNow;
                            recordMmPerRow = configuredMmPerRow;
                            recordWantsCloud = savePointCloud;
                            recording = true;
                            sensorWasHigh = true;
                            LiveLog.Write("Sensor high, recording started");
                            if (IsHandleCreated && !closing)
                            {
                                BeginInvoke(new Action(delegate
                                {
                                    captureButton.Text = "Stop and save (R)";
                                    SetStatus("SENSOR RECORDING. Any low signal saves it.");
                                }));
                            }
                        }
                        else if (!recordStopRequested)
                        {
                            sensorWasHigh = true;
                        }
                    }
                    else if (sensorWasHigh && recording)
                    {
                        sensorWasHigh = false;
                        recording = false;
                        recordStopRequested = true;
                        stopRequestedAt = DateTime.UtcNow;
                        LiveLog.Write("Sensor low, saving");
                        if (IsHandleCreated && !closing)
                        {
                            BeginInvoke(new Action(delegate
                            {
                                SetStatus("Sensor went low. Saving the recording...");
                            }));
                        }
                    }
                    else if (!recording && !recordStopRequested)
                    {
                        sensorWasHigh = false;
                    }
                }

                Thread.Sleep(8);
            }
        }

        private void FinishStoppedRecording()
        {
            string savedPath = null;
            lock (recordGate)
            {
                if (!recordStopRequested)
                {
                    return;
                }

                recordStopRequested = false;
                recording = false;
                savedPath = SaveRecordingLocked();
            }

            if (!IsHandleCreated || closing)
            {
                return;
            }

            string note = lastExportNote;
            string path = savedPath;
            BeginInvoke(new Action(delegate
            {
                captureButton.Text = "Record (R)";
                if (path != null)
                {
                    string text = "Saved " + path;
                    if (!string.IsNullOrEmpty(note))
                    {
                        text += Environment.NewLine + note;
                    }
                    SetStatus(text);
                }
                else if (useFrameTrigger)
                {
                    SetStatus("Sensor went low before any rows arrived. Waiting for the next high signal.");
                }
            }));
        }

        private void StartLive()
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
                framesShown = 0;
                fpsStamp = DateTime.UtcNow;
                FrameGrabber local = grabber;
                grabThread = new Thread(delegate() { GrabLoop(local); });
                grabThread.IsBackground = true;
                grabThread.Name = "RulerGrab";
                grabThread.Start();
                sensorRun = true;
                sensorThread = new Thread(delegate() { SensorLoop(); });
                sensorThread.IsBackground = true;
                sensorThread.Name = "RulerSensor";
                sensorThread.Start();
                LiveLog.Write("Grab started");
            }
        }

        private void StopLive()
        {
            Thread toJoin = null;
            Thread sensorToJoin = null;
            FrameGrabber toStop = null;
            lock (gate)
            {
                run = false;
                sensorRun = false;
                toStop = grabber;
                toJoin = grabThread;
                sensorToJoin = sensorThread;
            }

            if (toStop != null)
            {
                try
                {
                    toStop.Stop();
                }
                catch (Exception ex)
                {
                    LiveLog.Write("Stop: " + ex.Message);
                }
            }

            if (toJoin != null && toJoin.IsAlive && Thread.CurrentThread != toJoin)
            {
                toJoin.Join(4000);
            }

            if (sensorToJoin != null && sensorToJoin.IsAlive && Thread.CurrentThread != sensorToJoin)
            {
                sensorToJoin.Join(1000);
            }

            lock (gate)
            {
                if (grabber != null)
                {
                    grabber.Dispose();
                    grabber = null;
                }
                grabThread = null;
                sensorThread = null;
            }
        }

        private void GrabLoop(FrameGrabber localGrabber)
        {
            while (run)
            {
                try
                {
                    int waitMs = useFrameTrigger ? 200 : 3000;
                    GrabResult result = localGrabber.GrabNext(TimeSpan.FromMilliseconds(waitMs));
                    if (!run)
                    {
                        break;
                    }
                    if (result.HasTimedOut() || result.HasAborted() || !result.HasFrame())
                    {
                        if (recordStopRequested
                            && (DateTime.UtcNow - stopRequestedAt).TotalMilliseconds > 250)
                        {
                            FinishStoppedRecording();
                        }
                        else if (result.HasTimedOut() && !recording && IsHandleCreated && !closing
                                 && (useFrameTrigger || useEncoder))
                        {
                            string waiting = useFrameTrigger
                                ? "Waiting for the sensor. Pin 10 high starts the save, low writes it. Record is not required."
                                : "Waiting for the encoder. Each pulse is one row. Press R to record.";
                            BeginInvoke(new Action(delegate { SetStatus(waiting); }));
                        }
                        continue;
                    }

                    bool incomplete = result.HasIncompleteFrame();
                    IFrame frame = result.GetOrThrow(false);
                    try
                    {
                        Present(frame, incomplete);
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
                    LiveLog.Write(ex.ToString());
                    if (IsHandleCreated && !closing)
                    {
                        string message = ex.Message;
                        BeginInvoke(new Action(delegate { SetStatus(message); }));
                    }
                    break;
                }
            }
            LiveLog.Write("Grab loop ended");
        }

        private void Present(IFrame frame, bool incomplete)
        {
            IComponent range = frame.GetRange();
            string measured;
            Bitmap rangeBitmap = MakeRangeBitmap(range, out measured);
            Bitmap reflectanceBitmap = null;
            try
            {
                reflectanceBitmap = MakeReflectanceBitmap(frame.GetReflectance());
            }
            catch (NotAvailableException)
            {
            }

            framesShown++;
            double seconds = (DateTime.UtcNow - fpsStamp).TotalSeconds;
            double fps = seconds > 0.2 ? framesShown / seconds : 0;

            string savedPath = null;
            Bitmap passPreview = null;
            int passRows = 0;
            bool showRecording = false;
            if (recording || recordStopRequested)
            {
                passPreview = AppendRecording(frame, out savedPath, out passRows, out showRecording);
            }
            if (saveNext)
            {
                saveNext = false;
                savedPath = SaveCapture(frame, rangeBitmap, reflectanceBitmap);
            }

            if (closing || !IsHandleCreated)
            {
                rangeBitmap.Dispose();
                if (passPreview != null)
                {
                    passPreview.Dispose();
                }
                if (reflectanceBitmap != null)
                {
                    reflectanceBitmap.Dispose();
                }
                return;
            }

            string status;
            if (showRecording)
            {
                status = useFrameTrigger
                    ? "SENSOR RECORDING  " + passRows + " rows. A low signal saves it."
                    : "RECORDING  " + passRows + " rows. Press R again to save.";
                if (useEncoder)
                {
                    status += " Each row is one encoder pulse.";
                }
            }
            else
            {
                if (useFrameTrigger && !recording)
                {
                    status = "Sensor is low. Recording starts when pin 10 goes high.";
                }
                else if (useFrameTrigger && recording)
                {
                    status = "SENSOR RECORDING. Pin 10 is high. It saves when the sensor goes low.";
                }
                else
                {
                    status = "Frame " + frame.GetFrameId();
                }
                if (fps > 0)
                {
                    status += "    " + fps.ToString("0.0") + " frames/s";
                }
                if (incomplete)
                {
                    status += "    incomplete";
                }
            }
            status += Environment.NewLine + measured;
            if (savedPath != null)
            {
                status += Environment.NewLine + "Saved " + savedPath;
                if (!string.IsNullOrEmpty(lastExportNote))
                {
                    status += Environment.NewLine + lastExportNote;
                }
            }

            if (passPreview != null)
            {
                rangeBitmap.Dispose();
                rangeBitmap = passPreview;
            }
            rangeBitmap = CropBitmap(rangeBitmap);
            reflectanceBitmap = CropBitmap(reflectanceBitmap);

            if (framesShown == 1)
            {
                LiveLog.Write("First frame " + range.GetWidth() + "x" + range.GetDeliveredHeight()
                              + " " + measured.Replace(Environment.NewLine, " | "));
            }

            Bitmap rangeImage = rangeBitmap;
            Bitmap reflectanceImage = reflectanceBitmap;
            string statusText = status;
            BeginInvoke(new Action(delegate
            {
                SwapImage(rangeBox, rangeImage);
                if (reflectanceImage != null)
                {
                    SwapImage(reflectanceBox, reflectanceImage);
                }
                statusLabel.Text = statusText;
            }));
        }

        private void OnRoiMouseDown(object sender, MouseEventArgs e)
        {
            Rectangle area;
            if (e.Button != MouseButtons.Left || !TryImageRect(rangeBox, out area) || !area.Contains(e.Location))
            {
                return;
            }
            roiDragging = true;
            rangeBox.Capture = true;
            roiDragStart = e.Location;
            roiHasSelection = true;
            roiLeftFrac = FractionIn(area.Left, area.Width, e.X);
            roiRightFrac = roiLeftFrac;
            roiTopFrac = FractionIn(area.Top, area.Height, e.Y);
            roiBottomFrac = roiTopFrac;
            rangeBox.Invalidate();
        }

        private void OnRoiMouseMove(object sender, MouseEventArgs e)
        {
            Rectangle area;
            if (!roiDragging || !TryImageRect(rangeBox, out area))
            {
                return;
            }
            roiLeftFrac = FractionIn(area.Left, area.Width, roiDragStart.X);
            roiRightFrac = FractionIn(area.Left, area.Width, e.X);
            roiTopFrac = FractionIn(area.Top, area.Height, roiDragStart.Y);
            roiBottomFrac = FractionIn(area.Top, area.Height, e.Y);
            rangeBox.Invalidate();
        }

        private void OnRoiMouseUp(object sender, MouseEventArgs e)
        {
            Rectangle area;
            if (!roiDragging || !TryImageRect(rangeBox, out area))
            {
                roiDragging = false;
                return;
            }
            roiDragging = false;
            rangeBox.Capture = false;
            float left = FractionIn(area.Left, area.Width, roiDragStart.X);
            float right = FractionIn(area.Left, area.Width, e.X);
            float top = FractionIn(area.Top, area.Height, roiDragStart.Y);
            float bottom = FractionIn(area.Top, area.Height, e.Y);
            if (right < left)
            {
                float swap = left;
                left = right;
                right = swap;
            }
            if (bottom < top)
            {
                float swap = top;
                top = bottom;
                bottom = swap;
            }
            roiHasSelection = false;
            rangeBox.Invalidate();
            if ((right - left) < 0.02f || (bottom - top) < 0.02f)
            {
                return;
            }
            lock (cropGate)
            {
                float spanX = cropRight - cropLeft;
                float spanY = cropBottom - cropTop;
                float newLeft = cropLeft + (spanX * left);
                float newRight = cropLeft + (spanX * right);
                float newTop = cropTop + (spanY * top);
                float newBottom = cropTop + (spanY * bottom);
                cropLeft = newLeft;
                cropRight = newRight;
                cropTop = newTop;
                cropBottom = newBottom;
                cropActive = true;
            }
            SetStatus("Picture cropped to the box. Bar shapes are unchanged. Show full image clears it.");
        }

        private void OnRoiPaint(object sender, PaintEventArgs e)
        {
            Rectangle area;
            if (!roiHasSelection || !TryImageRect(rangeBox, out area))
            {
                return;
            }
            float left = roiLeftFrac;
            float right = roiRightFrac;
            if (right < left)
            {
                float swap = left;
                left = right;
                right = swap;
            }
            float top = roiTopFrac;
            float bottom = roiBottomFrac;
            if (bottom < top)
            {
                float swap = top;
                top = bottom;
                bottom = swap;
            }
            int x = area.Left + (int)Math.Round(area.Width * left);
            int y = area.Top + (int)Math.Round(area.Height * top);
            int w = (int)Math.Round(area.Width * (right - left));
            int h = (int)Math.Round(area.Height * (bottom - top));
            if (w < 1)
            {
                w = 1;
            }
            if (h < 1)
            {
                h = 1;
            }
            Rectangle mark = new Rectangle(x, y, w, h);
            using (Pen pen = new Pen(Color.DeepSkyBlue, 2f))
            {
                e.Graphics.DrawRectangle(pen, mark);
            }
        }

        private void OnFullSensorClick(object sender, EventArgs e)
        {
            roiXBox.Value = roiXBox.Minimum;
            roiWidthBox.Value = roiWidthBox.Maximum;
            roiYBox.Value = roiYBox.Minimum;
            roiHeightBox.Value = roiHeightBox.Maximum;
            roiHasSelection = false;
            lock (cropGate)
            {
                cropActive = false;
                cropLeft = 0f;
                cropTop = 0f;
                cropRight = 1f;
                cropBottom = 1f;
            }
            rangeBox.Invalidate();
            SetStatus("Full image restored. Sensor boxes are the full window. Press Apply so the camera uses them.");
        }

        private static float FractionIn(int origin, int size, int value)
        {
            if (size < 1)
            {
                return 0f;
            }
            float fraction = (float)(value - origin) / size;
            if (fraction < 0f)
            {
                return 0f;
            }
            if (fraction > 1f)
            {
                return 1f;
            }
            return fraction;
        }

        private Bitmap CropBitmap(Bitmap source)
        {
            if (source == null)
            {
                return null;
            }
            Rectangle crop = CropRectangle(source.Width, source.Height);
            if (crop.X == 0 && crop.Y == 0 && crop.Width == source.Width && crop.Height == source.Height)
            {
                return source;
            }
            if (source.PixelFormat != System.Drawing.Imaging.PixelFormat.Format8bppIndexed)
            {
                return source;
            }

            Bitmap dest = new Bitmap(crop.Width, crop.Height, System.Drawing.Imaging.PixelFormat.Format8bppIndexed);
            ColorPalette palette = dest.Palette;
            for (int i = 0; i < 256; i++)
            {
                palette.Entries[i] = Color.FromArgb(i, i, i);
            }
            dest.Palette = palette;

            BitmapData sourceData = source.LockBits(
                new Rectangle(0, 0, source.Width, source.Height),
                ImageLockMode.ReadOnly,
                source.PixelFormat);
            BitmapData destData = dest.LockBits(
                new Rectangle(0, 0, dest.Width, dest.Height),
                ImageLockMode.WriteOnly,
                dest.PixelFormat);
            byte[] row = new byte[crop.Width];
            for (int y = 0; y < crop.Height; y++)
            {
                IntPtr sourceRow = new IntPtr(sourceData.Scan0.ToInt64()
                    + ((long)(crop.Y + y) * sourceData.Stride)
                    + crop.X);
                IntPtr destRow = new IntPtr(destData.Scan0.ToInt64() + ((long)y * destData.Stride));
                System.Runtime.InteropServices.Marshal.Copy(sourceRow, row, 0, crop.Width);
                System.Runtime.InteropServices.Marshal.Copy(row, 0, destRow, crop.Width);
            }
            dest.UnlockBits(destData);
            source.UnlockBits(sourceData);
            source.Dispose();
            return dest;
        }

        private Rectangle CropRectangle(int width, int height)
        {
            float left;
            float top;
            float right;
            float bottom;
            bool active;
            lock (cropGate)
            {
                active = cropActive;
                left = cropLeft;
                top = cropTop;
                right = cropRight;
                bottom = cropBottom;
            }
            if (!active || width < 2 || height < 2)
            {
                return new Rectangle(0, 0, width, height);
            }
            int x0 = (int)Math.Round(width * left);
            int y0 = (int)Math.Round(height * top);
            int x1 = (int)Math.Round(width * right);
            int y1 = (int)Math.Round(height * bottom);
            if (x0 < 0)
            {
                x0 = 0;
            }
            if (y0 < 0)
            {
                y0 = 0;
            }
            if (x1 > width)
            {
                x1 = width;
            }
            if (y1 > height)
            {
                y1 = height;
            }
            if (x1 <= x0)
            {
                x1 = x0 + 1;
            }
            if (y1 <= y0)
            {
                y1 = y0 + 1;
            }
            return new Rectangle(x0, y0, x1 - x0, y1 - y0);
        }

        private byte[] CropGray(byte[] gray, int width, int height, out int cropWidth, out int cropHeight)
        {
            Rectangle crop = CropRectangle(width, height);
            cropWidth = crop.Width;
            cropHeight = crop.Height;
            if (crop.X == 0 && crop.Y == 0 && crop.Width == width && crop.Height == height)
            {
                return gray;
            }
            byte[] dest = new byte[crop.Width * crop.Height];
            for (int y = 0; y < crop.Height; y++)
            {
                Buffer.BlockCopy(
                    gray,
                    ((crop.Y + y) * width) + crop.X,
                    dest,
                    y * crop.Width,
                    crop.Width);
            }
            return dest;
        }

        private static float FractionAcross(Rectangle area, int x)
        {
            if (area.Width < 1)
            {
                return 0f;
            }
            float fraction = (float)(x - area.Left) / area.Width;
            if (fraction < 0f)
            {
                return 0f;
            }
            if (fraction > 1f)
            {
                return 1f;
            }
            return fraction;
        }

        private static bool TryImageRect(PictureBox box, out Rectangle area)
        {
            area = Rectangle.Empty;
            System.Drawing.Image image = box.Image;
            if (image == null || image.Width < 1 || image.Height < 1)
            {
                return false;
            }
            if (box.ClientSize.Width < 2 || box.ClientSize.Height < 2)
            {
                return false;
            }
            float imageRatio = (float)image.Width / image.Height;
            float boxRatio = (float)box.ClientSize.Width / box.ClientSize.Height;
            int drawWidth;
            int drawHeight;
            if (boxRatio > imageRatio)
            {
                drawHeight = box.ClientSize.Height;
                drawWidth = (int)Math.Round(drawHeight * imageRatio);
            }
            else
            {
                drawWidth = box.ClientSize.Width;
                drawHeight = (int)Math.Round(drawWidth / imageRatio);
            }
            if (drawWidth < 1)
            {
                drawWidth = 1;
            }
            if (drawHeight < 1)
            {
                drawHeight = 1;
            }
            int x = (box.ClientSize.Width - drawWidth) / 2;
            int y = (box.ClientSize.Height - drawHeight) / 2;
            area = new Rectangle(x, y, drawWidth, drawHeight);
            return true;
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

        private static Bitmap MakeRangeBitmap(IComponent range, out string measured)
        {
            int width = (int)range.GetWidth();
            int height = (int)range.GetDeliveredHeight();
            ushort[] raw = ReadUInt16(range, width, height);
            AxisTransform zAxis = range.GetCoordinateSystem().C.Transform;
            double zMin = zAxis.TransformedMin();
            double zMax = zAxis.TransformedMax();
            double span = zMax - zMin;
            if (span < 1e-9)
            {
                span = 1;
            }

            byte[] gray = new byte[width * height];
            int valid = 0;
            double sampleMin = 0;
            double sampleMax = 0;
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

                if (valid == 0 || z < sampleMin)
                {
                    sampleMin = z;
                }
                if (valid == 0 || z > sampleMax)
                {
                    sampleMax = z;
                }
                valid++;

                double scaled = (z - zMin) / span * 255.0;
                if (scaled < 1)
                {
                    scaled = 1;
                }
                if (scaled > 255)
                {
                    scaled = 255;
                }
                gray[i] = (byte)scaled;
            }

            double percent = gray.Length == 0 ? 0 : 100.0 * valid / gray.Length;
            measured = "Valid pixels " + percent.ToString("0.0") + "%    measurable "
                       + zMin.ToString("0.#") + " to " + zMax.ToString("0.#") + " mm";
            if (valid > 0)
            {
                measured += Environment.NewLine + "This frame " + sampleMin.ToString("0.###")
                            + " to " + sampleMax.ToString("0.###") + " mm";
            }
            else
            {
                measured += Environment.NewLine + "Nothing in the laser plane inside that window.";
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
                    if (raw[i] > max)
                    {
                        max = raw[i];
                    }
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
                    if (raw[i] > max)
                    {
                        max = raw[i];
                    }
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

        private Bitmap AppendRecording(IFrame frame, out string savedPath, out int passRows, out bool showRecording)
        {
            IComponent range = frame.GetRange();
            int width = (int)range.GetWidth();
            int height = (int)range.GetDeliveredHeight();
            ushort[] raw = ReadUInt16(range, width, height);
            byte[] reflectance = null;
            try
            {
                IComponent component = frame.GetReflectance();
                if (component.GetBitsPerPixel() == 8)
                {
                    reflectance = ReadBytes(component, width, height, 1);
                }
            }
            catch (NotAvailableException)
            {
                reflectance = null;
            }

            CoordinateSystem system = range.GetCoordinateSystem();
            AxisTransform zAxis = system.C.Transform;
            double z1 = zAxis.Apply(1.0);
            double z2 = zAxis.Apply(2.0);
            double scale = z2 - z1;
            double offset = z1 - scale;
            AxisTransform xAxis = system.A.Transform;
            double columnPitch = Math.Abs(xAxis.Apply(1.0) - xAxis.Apply(0.0));
            if (columnPitch < 0.02 || columnPitch > 2.0)
            {
                columnPitch = 0.077781476;
            }

            savedPath = null;
            Bitmap preview = null;
            bool saveRemainder = false;
            bool keep = recording || recordStopRequested;
            lock (recordGate)
            {
                if (keep && (recordWidth == 0 || width == recordWidth))
                {
                    if (recordWidth == 0)
                    {
                        recordWidth = width;
                        recordZMin = zAxis.TransformedMin();
                        recordZMax = zAxis.TransformedMax();
                        recordZScale = scale;
                        recordZOffset = offset;
                        recordColumnPitch = columnPitch;
                        recordXOrigin = xAxis.Apply(0.0);
                    }

                    bool[] gapBefore = GapBeforeRow(frame, height);
                    int y = 0;
                    while (y < height)
                    {
                        if (gapBefore[y])
                        {
                            if (recordRows > 0)
                            {
                                savedPath = SaveRecordingLocked();
                                recordStopRequested = false;
                                recording = true;
                                sensorWasHigh = true;
                                recordStarted = DateTime.UtcNow;
                                recordMmPerRow = configuredMmPerRow;
                                recordWantsCloud = savePointCloud;
                            }
                            y++;
                            continue;
                        }

                        int end = y + 1;
                        while (end < height && !gapBefore[end])
                        {
                            end++;
                        }
                        AppendRows(raw, reflectance, width, y, end - y);
                        y = end;
                    }

                    if ((DateTime.UtcNow - recordStarted).TotalSeconds >= 60)
                    {
                        recording = false;
                        saveRemainder = true;
                    }
                }
                if (recordStopRequested && recordRows > 0)
                {
                    recordStopRequested = false;
                    recording = false;
                    saveRemainder = true;
                }
                showRecording = recording;
                passRows = recordRows;
                if (showRecording && recordRows > 0)
                {
                    preview = PreviewLocked(800);
                }
                if (saveRemainder && recordRows > 0)
                {
                    savedPath = SaveRecordingLocked();
                    showRecording = false;
                }
            }

            if (savedPath != null && !recording && IsHandleCreated)
            {
                BeginInvoke(new Action(delegate
                {
                    captureButton.Text = "Record (R)";
                }));
            }
            return preview;
        }

        private Bitmap PreviewLocked(int maxRows)
        {
            int rows = recordRows < maxRows ? recordRows : maxRows;
            ushort[] tail = CopyTail(rows);
            byte[] gray = MapRange(tail, recordZScale, recordZOffset, recordZMin, recordZMax);
            int fitted = FittedRows(rows);
            gray = ResampleRows(gray, recordWidth, rows, fitted);
            return GrayBitmap(recordWidth, fitted, gray);
        }

        private int FittedRows(int rows)
        {
            // Make one display pixel square in millimetres: stretch travel when
            // encoder mm/row is larger than column pitch (Ruler3020 + 0.228 mm),
            // or compress when a fine divider made Y too tall.
            double pitch = recordColumnPitch;
            double mm = recordMmPerRow;
            if (rows < 1 || pitch < 1e-6 || mm < 1e-6)
            {
                return rows;
            }
            int fitted = (int)Math.Round(rows * mm / pitch);
            if (fitted < 1)
            {
                return 1;
            }
            if (fitted > 8000)
            {
                return 8000;
            }
            return fitted;
        }

        private static byte[] ResampleRows(byte[] source, int width, int srcRows, int dstRows)
        {
            if (dstRows == srcRows || srcRows < 1 || width < 1)
            {
                return source;
            }
            byte[] dst = new byte[width * dstRows];
            for (int y = 0; y < dstRows; y++)
            {
                int srcY = (int)((long)y * srcRows / dstRows);
                if (srcY >= srcRows)
                {
                    srcY = srcRows - 1;
                }
                Buffer.BlockCopy(source, srcY * width, dst, y * width, width);
            }
            return dst;
        }

        private ushort[] CopyTail(int rows)
        {
            ushort[] tail = new ushort[recordWidth * rows];
            int destRow = rows;
            for (int chunkIndex = recordRange.Count - 1; chunkIndex >= 0 && destRow > 0; chunkIndex--)
            {
                ushort[] chunk = recordRange[chunkIndex];
                int chunkRows = chunk.Length / recordWidth;
                int take = chunkRows < destRow ? chunkRows : destRow;
                int srcRow = chunkRows - take;
                Buffer.BlockCopy(
                    chunk,
                    srcRow * recordWidth * 2,
                    tail,
                    (destRow - take) * recordWidth * 2,
                    take * recordWidth * 2);
                destRow -= take;
            }
            return tail;
        }

        private string SaveRecordingLocked()
        {
            if (recordRows == 0 || recordWidth == 0)
            {
                ClearRecordingBuffers();
                return null;
            }

            ushort[] stacked = new ushort[recordWidth * recordRows];
            int offset = 0;
            for (int i = 0; i < recordRange.Count; i++)
            {
                Buffer.BlockCopy(recordRange[i], 0, stacked, offset, recordRange[i].Length * 2);
                offset += recordRange[i].Length * 2;
            }

            Directory.CreateDirectory(capturesDirectory);
            string stem = Path.Combine(
                capturesDirectory,
                "pass_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
            byte[] gray = MapRange(stacked, recordZScale, recordZOffset, recordZMin, recordZMax);
            int fittedRows = FittedRows(recordRows);
            gray = ResampleRows(gray, recordWidth, recordRows, fittedRows);
            int savedWidth;
            int savedHeight;
            gray = CropGray(gray, recordWidth, fittedRows, out savedWidth, out savedHeight);
            using (Bitmap bitmap = GrayBitmap(savedWidth, savedHeight, gray))
            {
                bitmap.Save(stem + "_range.png", ImageFormat.Png);
            }

            if (recordReflectance.Count > 0)
            {
                int reflectanceRows = 0;
                for (int i = 0; i < recordReflectance.Count; i++)
                {
                    reflectanceRows += recordReflectance[i].Length / recordWidth;
                }
                byte[] rawReflectance = new byte[recordWidth * reflectanceRows];
                int dest = 0;
                for (int i = 0; i < recordReflectance.Count; i++)
                {
                    Buffer.BlockCopy(recordReflectance[i], 0, rawReflectance, dest, recordReflectance[i].Length);
                    dest += recordReflectance[i].Length;
                }
                byte[] stretched = Stretch8(rawReflectance);
                int fittedReflectance = FittedRows(reflectanceRows);
                stretched = ResampleRows(stretched, recordWidth, reflectanceRows, fittedReflectance);
                int savedReflectanceWidth;
                int savedReflectanceHeight;
                stretched = CropGray(
                    stretched, recordWidth, fittedReflectance, out savedReflectanceWidth, out savedReflectanceHeight);
                using (Bitmap bitmap = GrayBitmap(savedReflectanceWidth, savedReflectanceHeight, stretched))
                {
                    bitmap.Save(stem + "_reflectance.png", ImageFormat.Png);
                }
            }

            if (recordWantsCloud)
            {
                try
                {
                    // Build PCD from the stacked range we already keep. The old
                    // iCon path needed retained IFrame objects, which were never
                    // added to recordFrames, so the cloud never wrote.
                    byte[] stackedReflectance = null;
                    if (recordReflectance.Count > 0)
                    {
                        int reflectanceRows = 0;
                        for (int i = 0; i < recordReflectance.Count; i++)
                        {
                            reflectanceRows += recordReflectance[i].Length / recordWidth;
                        }
                        stackedReflectance = new byte[recordWidth * reflectanceRows];
                        int dest = 0;
                        for (int i = 0; i < recordReflectance.Count; i++)
                        {
                            Buffer.BlockCopy(
                                recordReflectance[i], 0, stackedReflectance, dest,
                                recordReflectance[i].Length);
                            dest += recordReflectance[i].Length;
                        }
                    }
                    string pcdPath = WritePointCloudPcd(
                        stem + ".pcd", stacked, recordWidth, recordRows, stackedReflectance);
                    lastExportNote = "Point cloud " + pcdPath;
                    LiveLog.Write(lastExportNote);
                }
                catch (Exception ex)
                {
                    lastExportNote = "Point cloud save failed: " + ex.Message;
                    LiveLog.Write(ex.ToString());
                }
            }
            else
            {
                lastExportNote = "Point cloud not saved.";
            }

            LiveLog.Write("Saved pass " + stem
                          + " rows " + recordRows
                          + " fitted " + FittedRows(recordRows)
                          + " column pitch " + recordColumnPitch.ToString("0.####")
                          + " mm/row " + recordMmPerRow.ToString("0.####"));
            ClearRecordingBuffers();
            return stem;
        }

        private void ClearRecordingBuffers()
        {
            recordRange.Clear();
            recordReflectance.Clear();
            ReleaseRecordFrames();
            recordRows = 0;
            recordWidth = 0;
        }

        private bool[] GapBeforeRow(IFrame frame, int height)
        {
            bool[] gap = new bool[height];
            LineMetadataList meta = null;
            try
            {
                meta = frame.GetLineMetadata();
            }
            catch (Exception ex)
            {
                LiveLog.Write("Line metadata: " + ex.Message);
            }

            int count = meta == null ? 0 : meta.Count;
            bool sawActive = false;
            for (int i = 0; i < height && i < count; i++)
            {
                if (meta[i].FrameTriggerActive)
                {
                    sawActive = true;
                    break;
                }
            }

            for (int y = 0; y < height; y++)
            {
                bool active = y < count && meta[y].FrameTriggerActive;
                ulong timestamp = y < count ? meta[y].Timestamp : 0;
                bool timeGap = recordHaveTimestamp
                    && timestamp > recordLastTimestamp
                    && (timestamp - recordLastTimestamp) > 40000000UL;
                if (timeGap || (sawActive && y < count && !active))
                {
                    gap[y] = true;
                }
                if (timestamp != 0)
                {
                    recordLastTimestamp = timestamp;
                    recordHaveTimestamp = true;
                }
            }
            return gap;
        }

        private void AppendRows(ushort[] raw, byte[] reflectance, int width, int y0, int rows)
        {
            if (rows < 1 || width != recordWidth)
            {
                return;
            }

            ushort[] slice = new ushort[width * rows];
            Buffer.BlockCopy(raw, y0 * width * 2, slice, 0, rows * width * 2);
            recordRange.Add(slice);
            if (reflectance != null)
            {
                byte[] part = new byte[width * rows];
                Buffer.BlockCopy(reflectance, y0 * width, part, 0, part.Length);
                recordReflectance.Add(part);
            }
            recordRows += rows;
        }

        private void ReleaseRecordFrames()
        {
            for (int i = 0; i < recordFrames.Count; i++)
            {
                try
                {
                    recordFrames[i].Release();
                }
                catch (Exception)
                {
                }
            }
            recordFrames.Clear();
        }

        /// <summary>
        /// Write a binary PCD from stacked range (+ optional reflectance intensity).
        /// Uses encoder mm/row for Y so travel matches the aspect-corrected PNG.
        /// </summary>
        private string WritePointCloudPcd(
            string path, ushort[] stacked, int width, int rows, byte[] reflectance)
        {
            int count = 0;
            for (int i = 0; i < stacked.Length; i++)
            {
                if (stacked[i] != 0) count++;
            }

            StringBuilder header = new StringBuilder();
            header.AppendLine("# .PCD v0.7 - Point Cloud Data file format");
            header.AppendLine("VERSION 0.7");
            header.AppendLine("FIELDS x y z intensity");
            header.AppendLine("SIZE 4 4 4 4");
            header.AppendLine("TYPE F F F F");
            header.AppendLine("COUNT 1 1 1 1");
            header.AppendLine("WIDTH " + count);
            header.AppendLine("HEIGHT 1");
            header.AppendLine("VIEWPOINT 0 0 0 1 0 0 0");
            header.AppendLine("POINTS " + count);
            header.Append("DATA binary\n");

            using (FileStream stream = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                byte[] headerBytes = Encoding.ASCII.GetBytes(header.ToString());
                stream.Write(headerBytes, 0, headerBytes.Length);

                byte[] sample = new byte[16];
                for (int y = 0; y < rows; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int i = y * width + x;
                        ushort code = stacked[i];
                        if (code == 0) continue;

                        float fx = (float)(recordXOrigin + x * recordColumnPitch);
                        float fy = (float)(y * recordMmPerRow);
                        float fz = (float)(recordZOffset + code * recordZScale);
                        float intensity = 0f;
                        if (reflectance != null && i < reflectance.Length)
                        {
                            intensity = reflectance[i];
                        }

                        WriteFloatLe(sample, 0, fx);
                        WriteFloatLe(sample, 4, fy);
                        WriteFloatLe(sample, 8, fz);
                        WriteFloatLe(sample, 12, intensity);
                        stream.Write(sample, 0, 16);
                    }
                }
            }

            LiveLog.Write("Point cloud " + count + " points  y-step "
                          + recordMmPerRow.ToString("0.####") + " mm");
            return path;
        }

        private static void WriteFloatLe(byte[] buffer, int offset, float value)
        {
            byte[] bits = BitConverter.GetBytes(value);
            if (!BitConverter.IsLittleEndian)
            {
                Array.Reverse(bits);
            }
            Buffer.BlockCopy(bits, 0, buffer, offset, 4);
        }

        private void ExportPointCloud(string stem)
        {
            // Kept for the single-frame Capture path that still writes iCon via frame.Save.
            lastExportNote = "";
            string xmlPath = stem + ".xml";
            string pcdPath = stem + ".pcd";
            if (!File.Exists(xmlPath) || !File.Exists(stem + ".dat"))
            {
                lastExportNote = "iCon files were not written.";
                LiveLog.Write(lastExportNote + " " + stem);
                return;
            }

            string python = FindPython();
            string script = Path.GetFullPath(Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                "..",
                "export_icon_cloud.py"));
            if (python == null || !File.Exists(script))
            {
                lastExportNote = "Point cloud export skipped. iCon files are saved.";
                LiveLog.Write(lastExportNote + " python=" + python + " script=" + script);
                return;
            }

            ProcessStartInfo info = new ProcessStartInfo();
            info.FileName = python;
            info.Arguments = "\"" + script + "\" \"" + xmlPath + "\" \"" + pcdPath + "\"";
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            string output = "";
            string error = "";
            using (Process process = Process.Start(info))
            {
                Thread errorReader = new Thread(delegate()
                {
                    error = process.StandardError.ReadToEnd();
                });
                errorReader.IsBackground = true;
                errorReader.Start();
                output = process.StandardOutput.ReadToEnd();
                if (!process.WaitForExit(180000))
                {
                    try { process.Kill(); }
                    catch (Exception) { }
                    lastExportNote = "Point cloud export timed out. iCon files are saved.";
                    LiveLog.Write(lastExportNote);
                    return;
                }
                errorReader.Join(5000);
                if (process.ExitCode != 0)
                {
                    lastExportNote = "Point cloud export failed. iCon files are saved.";
                    LiveLog.Write(lastExportNote + " " + output + " " + error);
                    return;
                }
            }

            lastExportNote = "Point cloud " + pcdPath;
            LiveLog.Write(output.Trim());
        }

        private static string FindPython()
        {
            string local = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "Python", "Python312", "python.exe");
            if (File.Exists(local)) return local;
            string[] names = new string[] { "python.exe", "python3.exe", "py.exe" };
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] parts = pathEnv.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            for (int p = 0; p < parts.Length; p++)
            {
                for (int n = 0; n < names.Length; n++)
                {
                    string candidate = Path.Combine(parts[p].Trim(), names[n]);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            return null;
        }

        private static byte[] MapRange(ushort[] raw, double scale, double offset, double zMin, double zMax)
        {
            double span = zMax - zMin;
            if (span < 1e-9)
            {
                span = 1;
            }
            byte[] gray = new byte[raw.Length];
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] == 0)
                {
                    continue;
                }
                double z = offset + raw[i] * scale;
                double scaled = (z - zMin) / span * 255.0;
                if (scaled < 1)
                {
                    scaled = 1;
                }
                if (scaled > 255)
                {
                    scaled = 255;
                }
                gray[i] = (byte)scaled;
            }
            return gray;
        }

        private static byte[] Stretch8(byte[] raw)
        {
            int max = 1;
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] > max)
                {
                    max = raw[i];
                }
            }
            byte[] gray = new byte[raw.Length];
            for (int i = 0; i < raw.Length; i++)
            {
                gray[i] = (byte)(raw[i] * 255 / max);
            }
            return gray;
        }

        private string SaveCapture(IFrame frame, Bitmap rangeBitmap, Bitmap reflectanceBitmap)
        {
            Directory.CreateDirectory(capturesDirectory);
            captureSerial++;
            string stem = Path.Combine(
                capturesDirectory,
                "live_" + DateTime.Now.ToString("yyyyMMdd_HHmmss")
                + "_" + captureSerial.ToString("00"));
            frame.Save(stem);
            ExportPointCloud(stem);
            rangeBitmap.Save(stem + "_range.png", ImageFormat.Png);
            if (reflectanceBitmap != null)
            {
                reflectanceBitmap.Save(stem + "_reflectance.png", ImageFormat.Png);
            }
            LiveLog.Write("Saved " + stem);
            return stem;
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

        private static byte[] ReadBytes(IComponent component, int width, int height, int bytesPerPixel)
        {
            int stride = (int)component.GetStride();
            byte[] pixels = new byte[width * height * bytesPerPixel];
            IntPtr source = component.GetData();
            int rowBytes = width * bytesPerPixel;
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

        private void SetStatus(string text)
        {
            statusLabel.Text = text;
        }
    }
}
