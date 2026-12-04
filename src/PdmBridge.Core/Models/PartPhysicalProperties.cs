using System;
using System.Globalization;

namespace PdmBridge.Core.Models
{
    /// <summary>
    /// Parçanın SOLIDWORKS'ün hesapladığı fiziksel özellikleri; görev panelinden check-in yapılırken eklenti okur ve o sürümün
    /// geçmiş kaydına yazılır (Detaylar penceresi buradan gösterir). Kasa Gezgini'nden yapılan check-in'lerde yoktur.
    /// </summary>
    public sealed class PartPhysicalProperties
    {
        /// <summary>Atanan malzeme (ör. "AISI 1020"). Boş: malzeme atanmamış.</summary>
        public string Material { get; set; } = string.Empty;

        /// <summary>
        /// SOLIDWORKS'ün kütle hesabı (kg). Malzeme atanmamışsa null: SOLIDWORKS o durumda varsayılan bir yoğunlukla
        /// hesaplar ve sonuç yanıltıcı olur.
        /// </summary>
        public double? MassKg { get; set; }

        /// <summary>Sınır kutusu boyutları (mm), parçanın koordinat eksenlerine göre.</summary>
        public double SizeXmm { get; set; }
        public double SizeYmm { get; set; }
        public double SizeZmm { get; set; }

        /// <summary>Hesabın yapıldığı konfigürasyon.</summary>
        public string Configuration { get; set; } = string.Empty;

        public bool HasMaterial => !string.IsNullOrWhiteSpace(Material);
        public bool HasSize => SizeXmm > 0 || SizeYmm > 0 || SizeZmm > 0;

        private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

        /// <summary>"1,245 kg" ya da 1 kg altında "245 g".</summary>
        public static string FormatMass(double kg) =>
            kg >= 1 ? kg.ToString("0.###", Tr) + " kg" : (kg * 1000).ToString("0.#", Tr) + " g";

        /// <summary>"120 × 40 × 10 mm".</summary>
        public string SizeText =>
            $"{Dim(SizeXmm)} × {Dim(SizeYmm)} × {Dim(SizeZmm)} mm";

        private static string Dim(double mm) => Math.Round(mm, mm >= 100 ? 0 : 1).ToString("0.#", Tr);
    }
}
