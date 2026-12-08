using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Ipc;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Kasa Gezgini ve sağ tık menüsünden montaj check-out edilirken içindeki parçaları da check-out etmeyi önerir.
    /// Referans listesi, montajın son check-in'inde Drive'a yazılan listeden gelir.
    /// </summary>
    internal static class AssemblyChildCheckOut
    {
        /// <summary>Kullanıcı "Evet" derse eklenecek alt dosya yollarını (kasa-göreli), aksi halde boş liste döner.</summary>
        public static async Task<List<string>> AskAsync(
            IWin32Window? owner,
            IReadOnlyList<string> selectedPaths,
            Func<IpcRequest, Task<IpcResponse>> send)
        {
            var assemblies = selectedPaths.Where(AssemblyCheckOutPrompt.IsAssemblyPath).ToList();
            if (assemblies.Count == 0)
                return new List<string>();

            IpcResponse refs;
            try
            {
                refs = await send(new IpcRequest { Command = IpcCommandType.GetReferences, FilePaths = assemblies });
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Montaj referansları alınamadı; yalnızca seçili dosyalar check-out edilecek.", ex);
                return new List<string>();
            }

            var candidates = AssemblyCheckOutPrompt.Candidates(refs.FileStatuses, selectedPaths);
            if (!refs.Success || candidates.Count == 0)
                return new List<string>();

            var lockedByOthers = AssemblyCheckOutPrompt.LockedByOthers(refs.FileStatuses);
            var text = AssemblyCheckOutPrompt.BuildMessage(assemblies, candidates, lockedByOthers);
            var answer = owner == null
                ? MessageBox.Show(text, AssemblyCheckOutPrompt.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question)
                : MessageBox.Show(UiOwner.Of(owner), text, AssemblyCheckOutPrompt.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question);

            return answer == DialogResult.Yes
                ? candidates.Select(c => c.RelativePath).ToList()
                : new List<string>();
        }
    }
}
