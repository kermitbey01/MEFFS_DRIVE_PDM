using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Shared.UI;

namespace PdmBridge.Agent.UI
{
    /// <summary>
    /// Detaylar başlığı: parçanın malzemesi, SOLIDWORKS'ün hesapladığı ağırlığı ve ölçüleri. Değerler o sürümün check-in
    /// kaydından gelir (görev panelinden check-in yapılırken eklenti okur). Malzeme yoksa ağırlık boş kalır ve uyarı çıkar.
    /// </summary>
    internal sealed partial class FileDetailsForm
    {
        private Label _physical = null!;
        private int _physicalRequest;

        private Label CreatePhysicalLabel()
        {
            _physical = new EllipsisLabel
            {
                Dock = DockStyle.Bottom,
                Height = 36,
                ForeColor = Color.FromArgb(40, 40, 40),
                Visible = false
            };
            return _physical;
        }

        private async Task LoadPhysicalAsync(VaultFile f)
        {
            int request = ++_physicalRequest;
            bool isPart = string.Equals(Path.GetExtension(f.RelativePath), ".sldprt", StringComparison.OrdinalIgnoreCase);
            _physical.Visible = isPart;
            if (!isPart)
                return;
            SetPhysical("Malzeme / ağırlık: yükleniyor…", false);

            var remote = _runtime.Remote;
            if (remote == null || string.IsNullOrEmpty(f.FileId))
            {
                SetPhysical("Malzeme / ağırlık: dosya henüz kasada değil.", false);
                return;
            }

            HistoryEntry? entry = null;
            try
            {
                var history = await remote.GetHistoryAsync(f.FileId, CancellationToken.None);
                entry = history
                    .Where(h => h.Version == f.Version && h.Physical != null) // check-in ya da değişmeyen check-in kaydı
                    .OrderBy(h => h.TimestampUtc)
                    .LastOrDefault();
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Malzeme/ağırlık okunamadı: {f.RelativePath}", ex);
            }
            if (request != _physicalRequest || IsDisposed)
                return;

            var p = entry?.Physical;
            if (p == null)
            {
                SetPhysical("Ağırlık: —   Ölçüler: —\n" +
                            "Bu sürüm SOLIDWORKS görev panelinden check-in yapılmadığı için malzeme ve ağırlık bilgisi yok.", false);
                return;
            }

            var size = p.HasSize ? p.SizeText : "—";
            var config = string.IsNullOrEmpty(p.Configuration) ? string.Empty : $"   ({p.Configuration})";
            if (!p.HasMaterial)
            {
                SetPhysical($"Malzeme: —   Ağırlık: —   Ölçüler: {size}{config}\n" +
                            "⚠ Malzeme atanmamış: ağırlık hesaplanmadı. SOLIDWORKS'te malzeme atayıp check-in yapın.", true);
                return;
            }
            var mass = p.MassKg.HasValue ? PartPhysicalProperties.FormatMass(p.MassKg.Value) : "—";
            SetPhysical($"Malzeme: {p.Material}   Ağırlık: {mass}\nÖlçüler: {size}{config}", false);
            HoverTips.SetStatic(_physical,
                "SOLIDWORKS'ün atanan malzemeye göre hesapladığı kütle. Ölçüler parçanın koordinat eksenlerine göre sınır " +
                "kutusudur. Değerler bu sürümün check-in'inde kaydedildi.");
        }

        private void SetPhysical(string text, bool warning)
        {
            _physical.Text = text;
            _physical.ForeColor = warning ? Color.FromArgb(170, 70, 0) : Color.FromArgb(40, 40, 40);
            _physical.Font = new Font(_info.Font, warning ? FontStyle.Bold : FontStyle.Regular);
        }
    }
}
