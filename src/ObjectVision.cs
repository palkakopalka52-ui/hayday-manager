using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FarmDesk
{
    internal sealed class DetectedField
    {
        public readonly Rectangle Kiosk;
        public readonly Point[] Plots;
        public readonly int Confidence;
        public readonly bool RecoveredCorner;

        public DetectedField(Rectangle kiosk, Point[] plots, int confidence, bool recoveredCorner)
        {
            Kiosk = kiosk;
            Plots = plots;
            Confidence = confidence;
            RecoveredCorner = recoveredCorner;
        }
    }

    internal sealed class ObjectVision : IDisposable
    {
        public Rectangle? Find(Bitmap frame, VisualMarker marker, Rectangle expected, int radius, CancellationToken stop,
            string shape = null)
        {
            if (marker == null || marker.Rgb == null || marker.Rgb.Length != 64)
                return null;
            string result = Run(frame, stop, String.Format(CultureInfo.InvariantCulture,
                "marker {0} {1} {2} {3} {4} {5}{6}", expected.X, expected.Y, expected.Width, expected.Height,
                radius, String.Join(",", marker.Rgb.Select(value => value.ToString(CultureInfo.InvariantCulture))),
                shape == null ? "" : " " + shape));
            int[] values = ParseNumbers(result);
            if (values == null || values.Length != 2) return null;
            var found = new Rectangle(values[0], values[1], expected.Width, expected.Height);
            if (!new Rectangle(0, 0, frame.Width, frame.Height).Contains(found)) return null;
            if (shape != null) return found;
            double score = ScreenVision.Distance(frame, marker, found);
            return score <= 19 && score <= ScreenVision.Distance(frame, marker, expected) ? found : (Rectangle?)null;
        }

        internal DetectedField FindField(Bitmap frame, CancellationToken stop)
        {
            int[] values = ParseNumbers(Run(frame, stop, "field-candidate"));
            if (values == null || values.Length < 8 || values.Length % 2 != 0 || values[1] < 0 || values[1] > 1)
                return null;
            bool recoveredCorner = values[1] == 1;
            if (values[0] < (recoveredCorner ? 810 : 820) || values[0] > 1000)
                return null;
            var bounds = new Rectangle(0, 0, frame.Width, frame.Height);
            var kiosk = new Rectangle(values[2], values[3], values[4], values[5]);
            if (kiosk.Width < 7 || kiosk.Height < 7 || !bounds.Contains(kiosk)) return null;
            var plots = new Point[(values.Length - 6) / 2];
            for (int index = 0; index < plots.Length; index++)
                plots[index] = new Point(values[6 + index * 2], values[7 + index * 2]);
            return plots.All(bounds.Contains) && plots.Distinct().Count() == plots.Length
                ? new DetectedField(kiosk, plots, values[0], recoveredCorner) : null;
        }

        internal Point[] FindSoldSlots(Bitmap frame, Point[] slots, CancellationToken stop)
        {
            if (slots.Length == 0) return new Point[0];
            string command = "sold-slots " + String.Join(" ", slots.Select(point =>
                String.Format(CultureInfo.InvariantCulture, "{0} {1}", point.X, point.Y)));
            int[] indices = ParseNumbers(Run(frame, stop, command));
            if (indices == null) return new Point[0];
            if (indices.Any(index => index < 0 || index >= slots.Length))
                throw new CycleStop("Распознавание вернуло неизвестную ячейку киоска.");
            return indices.Distinct().Select(index => slots[index]).ToArray();
        }

        private static int[] ParseNumbers(string output)
        {
            if (String.IsNullOrWhiteSpace(output)) return null;
            string[] parts = output.Trim().Split(' ');
            int[] values = new int[parts.Length];
            for (int index = 0; index < parts.Length; index++)
                if (!Int32.TryParse(parts[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[index]))
                    return null;
            return values;
        }

        internal Rectangle? FindSprite(Bitmap frame, string key, Rectangle region, CancellationToken stop)
        {
            if (!Sprites.Contains(key)) return null;
            string command = String.Format(CultureInfo.InvariantCulture, "sprite {0} {1} {2} {3} {4}",
                key, region.Left, region.Top, region.Right, region.Bottom);
            int[] values = ParseNumbers(Run(frame, stop, command));
            if (values == null || values.Length != 4) return null;
            var candidate = new Rectangle(values[0], values[1], values[2], values[3]);
            return candidate.Width > 0 && candidate.Height > 0 &&
                new Rectangle(0, 0, frame.Width, frame.Height).Contains(candidate) ? candidate : (Rectangle?)null;
        }

        private static readonly HashSet<string> Sprites = new HashSet<string>
        {
            "seed", "sickle", "wheat", "shopClose", "listingClose", "adIcon"
        };
        private Process worker;

        private string Run(Bitmap frame, CancellationToken stop, string command)
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                if (worker == null) worker = Start();
                Process process = worker;
                using (var image = new MemoryStream())
                {
                    frame.Save(image, ImageFormat.Png);
                    byte[] payload = image.ToArray();
                    byte[] header = Encoding.ASCII.GetBytes(payload.Length.ToString(CultureInfo.InvariantCulture) + " " + command + "\n");
                    var reply = Task.Run(() =>
                    {
                        Stream input = process.StandardInput.BaseStream;
                        input.Write(header, 0, header.Length);
                        input.Write(payload, 0, payload.Length);
                        input.Flush();
                        return process.StandardOutput.ReadLine();
                    });
                    var timeout = Stopwatch.StartNew();
                    while (!reply.IsCompleted && timeout.Elapsed.TotalSeconds < 10)
                    {
                        if (stop.WaitHandle.WaitOne(40)) stop.ThrowIfCancellationRequested();
                    }
                    if (!reply.IsCompleted) throw new CycleStop("Python не вернул результат распознавания за 10 секунд.");
                    string line = reply.GetAwaiter().GetResult();
                    if (line == null) throw new CycleStop("Процесс распознавания завершился. Проверь Python и OpenCV.");
                    return line;
                }
            }
            catch (IOException error)
            {
                Dispose();
                throw new CycleStop("Сбой связи с процессом распознавания. " + error.Message);
            }
            catch { Dispose(); throw; }
        }

        private static Process Start()
        {
            string folder = AppDomain.CurrentDomain.BaseDirectory;
            string script = Path.Combine(folder, "object-vision.py");
            if (!File.Exists(script)) throw new CycleStop("Файл распознавания object-vision.py отсутствует рядом с менеджером.");
            string bundled = Path.Combine(folder, "runtime", "python", "python.exe");
            string launcher = Path.Combine(folder, "py.exe");
            bool local = File.Exists(bundled);
            string executable = local ? bundled : File.Exists(launcher) ? launcher : "py.exe";
            string options = local ? "-I -X utf8" : "-3.12 -X utf8";
            try
            {
                return Process.Start(new ProcessStartInfo(executable, options + " \"" + script + "\" --worker")
                {
                    WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true
                });
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                throw new CycleStop("Не удалось запустить Python для распознавания. " + error.Message);
            }
        }

        public void Dispose()
        {
            Process process = worker;
            worker = null;
            if (process == null) return;
            try
            {
                process.StandardInput.Close();
                if (!process.WaitForExit(250)) process.Kill();
            }
            catch (InvalidOperationException) { }
            catch (IOException) { }
            finally { process.Dispose(); }
        }
    }
}
