using System;
using System.Net;
using System.Threading;
using Sick.GenIStream;

class WatchPin
{
    static int Main(string[] args)
    {
        string targetIp = args.Length > 0 ? args[0] : "169.254.0.82";
        string producer = System.IO.Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "SICKGigEVisionTL.cti");
        CameraDiscovery discovery = CameraDiscovery.CreateFromProducerFile(producer);
        Console.WriteLine("Scanning for the camera at " + targetIp + "...");
        DiscoveredCameraList found = discovery.ScanForCameras(TimeSpan.FromMilliseconds(3000));
        Console.WriteLine("Found " + found.Count + " camera(s).");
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
            Console.WriteLine("Connected. Watching pin 10 (FrameTriggerInput). Ctrl+C stops.");
            Console.WriteLine("This does not change any camera setting.");
            var parameters = camera.GetCameraParameters();
            var line = parameters.Line(LineId.FRAME_TRIGGER_INPUT);
            var counter = parameters.Counter(CounterId.FRAME_TRIGGER_COUNTER);
            bool previousKnown = false;
            bool previous = false;
            long edges = -1;
            DateTime lowStarted = DateTime.UtcNow;
            bool run = true;
            Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs cancelArgs)
            {
                cancelArgs.Cancel = true;
                run = false;
            };
            while (run)
            {
                bool level = line.LineStatus.Get();
                long count = Convert.ToInt64(counter.CounterValue.Get());
                if (!previousKnown || level != previous || count != edges)
                {
                    string note = "";
                    if (previousKnown && previous && !level)
                    {
                        lowStarted = DateTime.UtcNow;
                    }
                    else if (previousKnown && !previous && level)
                    {
                        double lowMs = (DateTime.UtcNow - lowStarted).TotalMilliseconds;
                        note = "  was LOW for " + lowMs.ToString("0") + " ms";
                    }
                    Console.WriteLine(
                        DateTime.Now.ToString("HH:mm:ss.fff")
                        + "  pin 10 "
                        + (level ? "HIGH" : "LOW")
                        + "  rising edges "
                        + count
                        + note);
                    previousKnown = true;
                    previous = level;
                    edges = count;
                }
                Thread.Sleep(2);
            }
            Console.WriteLine("Done.");
            return 0;
        }
        finally
        {
            camera.Dispose();
        }
    }
}
