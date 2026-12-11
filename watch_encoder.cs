using System;
using System.Net;
using System.Threading;
using Sick.GenIStream;

class WatchEncoder
{
    static int Main(string[] args)
    {
        string targetIp = args.Length > 0 ? args[0] : "169.254.0.82";
        string producer = System.IO.Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "SICKGigEVisionTL.cti");
        CameraDiscovery discovery = CameraDiscovery.CreateFromProducerFile(producer);
        Console.WriteLine("Scanning for the camera at " + targetIp + "...");
        DiscoveredCameraList found = discovery.ScanForCameras(TimeSpan.FromMilliseconds(3000));
        DiscoveredCamera chosen = null;
        foreach (DiscoveredCamera info in found)
        {
            Console.WriteLine(info.Model + " at " + info.IpAddress);
            if (string.Format("{0}", info.IpAddress) == targetIp)
            {
                chosen = info;
            }
        }

        ICamera camera;
        try
        {
            camera = chosen != null
                ? discovery.ConnectTo(chosen)
                : discovery.ConnectTo(IPAddress.Parse(targetIp));
        }
        catch (Exception ex)
        {
            Console.WriteLine("Connect failed: " + ex.Message);
            Console.WriteLine("Close Stream Setup / live_view / roller_demo first. Only one program can use the camera.");
            return 1;
        }

        try
        {
            Console.WriteLine("Connected. Printing encoder speed until you press Ctrl+C.");
            Console.WriteLine("Turn the roller / encoder shaft. Count should move.");
            // Optional 2nd arg: ab = A+B FourPhase (default a = SingleChannel / A-only).
            bool aOnly = !(args.Length > 1 && string.Equals(args[1], "ab", StringComparison.OrdinalIgnoreCase));
            // Omron E6B2 HTL (NPN open-collector) needs Line24V. Factory default is
            // RS422, which leaves A/B stuck LOW and EncoderValue at 0.
            // SingleChannel needs EncoderOutputMode Motion first, then counts A only.
            camera.WithRegisterStreaming(delegate(CameraParameters p)
            {
                p.Line(LineId.ENCODER_A_INPUT).LineFormat.Set(LineFormat.LINE_24V);
                p.Line(LineId.ENCODER_B_INPUT).LineFormat.Set(LineFormat.LINE_24V);
                if (aOnly)
                {
                    p.EncoderOutputMode.Set(EncoderOutputMode.MOTION);
                    p.EncoderMode.Set(EncoderMode.SINGLE_CHANNEL);
                }
                else
                {
                    p.EncoderMode.Set(EncoderMode.FOUR_PHASE);
                    p.EncoderOutputMode.Set(EncoderOutputMode.POSITION_UP);
                }
            });
            CameraParameters cam = camera.GetCameraParameters();
            var lineA = cam.Line(LineId.ENCODER_A_INPUT);
            var lineB = cam.Line(LineId.ENCODER_B_INPUT);
            Console.WriteLine(
                "LineFormat A=" + lineA.LineFormat.Get()
                + "  B=" + lineB.LineFormat.Get()
                + "  EncoderMode=" + cam.EncoderMode.Get()
                + "  OutputMode=" + cam.EncoderOutputMode.Get()
                + (aOnly ? "  (A-only)" : "  (A+B)"));
            bool running = true;
            Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                running = false;
            };
            long previous = Convert.ToInt64(cam.EncoderValue.Get());
            DateTime previousAt = DateTime.UtcNow;
            while (running)
            {
                Thread.Sleep(250);
                bool levelA = lineA.LineStatus.Get();
                bool levelB = lineB.LineStatus.Get();
                long value = Convert.ToInt64(cam.EncoderValue.Get());
                DateTime now = DateTime.UtcNow;
                double seconds = (now - previousAt).TotalSeconds;
                double perSecond = 0;
                if (seconds > 0)
                {
                    perSecond = (value - previous) / seconds;
                }
                Console.WriteLine(
                    now.ToString("HH:mm:ss")
                    + "  count "
                    + value
                    + "  "
                    + perSecond.ToString("0")
                    + " pulses/s  A "
                    + (levelA ? "HIGH" : "LOW")
                    + "  B "
                    + (levelB ? "HIGH" : "LOW"));
                previous = value;
                previousAt = now;
            }
            Console.WriteLine("Stopped.");
            return 0;
        }
        finally
        {
            camera.Dispose();
        }
    }
}
