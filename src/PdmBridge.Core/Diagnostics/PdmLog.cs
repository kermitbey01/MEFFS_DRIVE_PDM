using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;

namespace PdmBridge.Core.Diagnostics
{
    public enum PdmLogLevel
    {
        Debug = 0,
        Info = 1,
        Warn = 2,
        Error = 3
    }

    /// <summary>
    /// Bağımlılıksız, süreçler arası güvenli dosya logger'ı.
    /// Dosyalar: %LOCALAPPDATA%\PdmBridge\logs\{bileşen}-yyyyMMdd.log
    ///
    /// Serilog yerine bilinçli olarak kendi logger'ımız: SwAddin SOLIDWORKS süreci içinde (net48)
    /// çalışıyor ve diğer eklentilerle aynı AppDomain'i paylaşıyor; ek NuGet DLL'leri orada
    /// sürüm çakışmasına (binding redirect yok) yol açabiliyor. Tüm çağrılar bu sınıftan geçtiği için
    /// ileride Serilog'a geçmek tek dosyalık bir değişiklik olur.
    /// </summary>
    public static class PdmLog
    {
        private const long MaxFileBytes = 10L * 1024 * 1024;
        private const int RetentionDays = 14;

        private static readonly object Gate = new object();
        private static string _component = "pdmbridge";
        private static string? _logFolderOverride;
        private static bool _cleanupDone;
        private static readonly int Pid = SafeProcessId();

        public static PdmLogLevel MinimumLevel { get; set; } = PdmLogLevel.Info;

        public static string LogFolder =>
            _logFolderOverride ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PdmBridge",
                "logs");

        /// <summary>Süreç başında bir kez çağrılır (ör. "agent", "swaddin", "cli").</summary>
        public static void Initialize(string component, string? logFolder = null)
        {
            lock (Gate)
            {
                if (!string.IsNullOrWhiteSpace(component))
                    _component = new string(component.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
                if (!string.IsNullOrWhiteSpace(logFolder))
                    _logFolderOverride = logFolder;
                _cleanupDone = false;
            }

            Info($"Log başlatıldı (pid {Pid}, {Environment.MachineName}).");
        }

        public static void Debug(string message) => Write(PdmLogLevel.Debug, message, null);
        public static void Info(string message) => Write(PdmLogLevel.Info, message, null);
        public static void Warn(string message, Exception? ex = null) => Write(PdmLogLevel.Warn, message, ex);
        public static void Error(string message, Exception? ex = null) => Write(PdmLogLevel.Error, message, ex);

        /// <summary>Hata mesajını kullanıcıya gösteren UI catch blokları için: çağıran metot adını yazar.</summary>
        public static void Error(Exception ex, [CallerMemberName] string caller = "", [CallerFilePath] string file = "") =>
            Write(PdmLogLevel.Error, $"{Path.GetFileNameWithoutExtension(file)}.{caller} başarısız.", ex);

        public static void Write(PdmLogLevel level, string message, Exception? ex)
        {
            if (level < MinimumLevel)
                return;

            try
            {
                var sb = new StringBuilder();
                sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                sb.Append(" [").Append(LevelTag(level)).Append("] ");
                sb.Append('(').Append(Pid).Append(':').Append(Environment.CurrentManagedThreadId).Append(") ");
                sb.Append(message);
                if (ex != null)
                {
                    sb.AppendLine();
                    sb.Append("    ").Append(ex.ToString().Replace(Environment.NewLine, Environment.NewLine + "    "));
                }
                sb.AppendLine();

                var bytes = new UTF8Encoding(false).GetBytes(sb.ToString());

                lock (Gate)
                {
                    var folder = LogFolder;
                    Directory.CreateDirectory(folder);
                    var path = Path.Combine(folder, $"{_component}-{DateTime.Now:yyyyMMdd}.log");

                    RollIfTooLarge(path);

                    // Her yazımda aç/kapat: Agent, CLI ve SOLIDWORKS içindeki eklenti aynı klasöre yazabilir.
                    using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                    }

                    if (!_cleanupDone)
                    {
                        _cleanupDone = true;
                        DeleteOldLogs(folder);
                    }
                }
            }
            catch
            {
                // Logger'ın kendisi asla uygulamayı düşürmemeli; tek bilinçli sessiz catch budur.
                try { System.Diagnostics.Debug.WriteLine($"PdmLog yazılamadı: {message}"); }
                catch { /* yok say */ }
            }
        }

        private static void RollIfTooLarge(string path)
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length < MaxFileBytes)
                return;

            for (int i = 1; i < 100; i++)
            {
                var rolled = Path.Combine(
                    fi.DirectoryName ?? string.Empty,
                    $"{Path.GetFileNameWithoutExtension(path)}.{i}{fi.Extension}");
                if (!File.Exists(rolled))
                {
                    File.Move(path, rolled);
                    return;
                }
            }
        }

        private static void DeleteOldLogs(string folder)
        {
            var cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
            foreach (var f in new DirectoryInfo(folder).GetFiles("*.log"))
            {
                if (f.LastWriteTimeUtc < cutoff)
                {
                    try { f.Delete(); }
                    catch (IOException) { /* başka süreç kullanıyor olabilir, sonra silinir */ }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        private static string LevelTag(PdmLogLevel level)
        {
            switch (level)
            {
                case PdmLogLevel.Debug: return "DBG";
                case PdmLogLevel.Info: return "INF";
                case PdmLogLevel.Warn: return "WRN";
                case PdmLogLevel.Error: return "ERR";
                default: return level.ToString();
            }
        }

        private static int SafeProcessId()
        {
            try
            {
                using var p = Process.GetCurrentProcess();
                return p.Id;
            }
            catch
            {
                return 0;
            }
        }
    }
}
