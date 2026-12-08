using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace PdmBridge.Agent.UI
{
    /// <summary>Undo Check-out yerel değişiklikleri geri aldığı için her zaman kullanıcı onayı ister.</summary>
    internal static class UndoCheckOutConfirmation
    {
        public static bool Confirm(IWin32Window? owner, IReadOnlyList<string> paths)
        {
            if (paths == null || paths.Count == 0)
                return false;

            var names = paths.Select(p => Path.GetFileName(p)).Take(8).ToList();
            var list = string.Join("\n", names.Select(n => "  • " + n));
            if (paths.Count > names.Count)
                list += $"\n  … ve {paths.Count - names.Count} dosya daha";

            var text =
                $"Aşağıdaki {paths.Count} dosya için check-out iptal edilecek ve Drive'daki son sürüm geri yüklenecek:\n\n" +
                list + "\n\n" +
                "Check-in yapmadığınız yerel değişiklikler dosyadan geri alınır. Değişmiş dosyaların bir kopyası " +
                "aynı klasöre '<ad>.conflict-<kullanıcı>-<zaman>' olarak yedeklenir.\n\n" +
                "Devam edilsin mi?";

            var result = owner == null
                ? MessageBox.Show(text, "PDM Bridge — Undo Check-out Onayı", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2)
                : MessageBox.Show(UiOwner.Of(owner), text, "PDM Bridge — Undo Check-out Onayı", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);

            return result == DialogResult.Yes;
        }
    }
}
