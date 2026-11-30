using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows.Forms;

internal static class Launcher
{
    private const string Manager = "HayDayManager.exe";

    [STAThread]
    private static int Main()
    {
        try
        {
            string folder = ExtractRelease();
            using (Process.Start(new ProcessStartInfo(Path.Combine(folder, Manager))
            {
                WorkingDirectory = folder,
                UseShellExecute = false
            })) { }
            return 0;
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "Запуск Hay Day Менеджера", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static string ExtractRelease()
    {
        using (Stream payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("FarmDesk.ReleasePayload"))
        using (SHA256 sha = SHA256.Create())
        {
            if (payload == null) throw new InvalidDataException("Файлы релиза отсутствуют.");
            string id = BitConverter.ToString(sha.ComputeHash(payload)).Replace("-", "").Substring(0, 20);
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "HayDayManager", "releases");
            string folder = Path.Combine(root, id);
            if (IsReady(folder)) return folder;

            Directory.CreateDirectory(root);
            string staging = Path.Combine(root, ".extract-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(staging);
                payload.Position = 0;
                using (var archive = new ZipArchive(payload, ZipArchiveMode.Read, true))
                    archive.ExtractToDirectory(staging);
                if (!IsReady(staging)) throw new InvalidDataException("Архив релиза неполный.");
                if (Directory.Exists(folder) && !IsReady(folder))
                    folder = Path.Combine(root, id + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                try { Directory.Move(staging, folder); }
                catch (IOException) { if (!IsReady(folder)) throw; }
                return folder;
            }
            finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
        }
    }

    private static bool IsReady(string folder)
    {
        return File.Exists(Path.Combine(folder, Manager)) &&
            File.Exists(Path.Combine(folder, "object-vision.py")) &&
            File.Exists(Path.Combine(folder, "runtime", "python", "python.exe")) &&
            File.Exists(Path.Combine(folder, "vision-packages", "cv2", "cv2.pyd"));
    }
}
