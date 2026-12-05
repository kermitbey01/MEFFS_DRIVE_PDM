using System;
using System.Collections.Generic;
using System.Linq;

namespace PdmBridge.Core.Naming
{
    /// <summary>İsimlendirme listesindeki bir seçenek (takım, alt sistem, tür ya da yön).</summary>
    public sealed class NamingOption
    {
        public string Code { get; set; } = string.Empty;
        /// <summary>Listede kodun yanında görünen açıklama (ör. "Suspension – Süspansiyon").</summary>
        public string Description { get; set; } = string.Empty;
        /// <summary>Alt sistem için: hangi takıma ait (takım kodu).</summary>
        public string Team { get; set; } = string.Empty;
        /// <summary>Tür için: takım klasörü içindeki klasör (01_Parts...). Takım için: klasör adı (20_SU_Suspension).</summary>
        public string Folder { get; set; } = string.Empty;
        /// <summary>Tür için: SOLIDWORKS uzantısı (SLDPRT / SLDASM).</summary>
        public string Extension { get; set; } = string.Empty;
        /// <summary>Uzun açıklama (araç ipucu).</summary>
        public string Details { get; set; } = string.Empty;

        public string DisplayText => string.IsNullOrEmpty(Description) ? Code : $"{Code} – {Description}";
        public override string ToString() => DisplayText;
    }

    /// <summary>
    /// Parça isimlendirme listeleri: takımlar, takımların alt sistemleri, türler ve yön belirteçleri. Kaynağı ekibin
    /// düzenlediği Google Sheet / xlsx (bkz. <see cref="NamingCatalogXlsx"/>); okunamazsa yerleşik varsayılanlar.
    /// </summary>
    public sealed class NamingCatalog
    {
        public List<NamingOption> Teams { get; set; } = new List<NamingOption>();
        public List<NamingOption> Subsystems { get; set; } = new List<NamingOption>();
        public List<NamingOption> Types { get; set; } = new List<NamingOption>();
        public List<NamingOption> Directions { get; set; } = new List<NamingOption>();
        /// <summary>Listenin kaynağı ve zamanı (ör. "Google Sheet, 05.12.2026 17:10").</summary>
        public string Source { get; set; } = string.Empty;

        public IEnumerable<NamingOption> SubsystemsOf(string teamCode) =>
            Subsystems.Where(s => string.Equals(s.Team, teamCode, StringComparison.OrdinalIgnoreCase));

        public NamingOption? Team(string code) => Find(Teams, code);
        public NamingOption? Type(string code) => Find(Types, code);
        public NamingOption? Direction(string code) => Find(Directions, code);
        public NamingOption? Subsystem(string team, string code) =>
            SubsystemsOf(team).FirstOrDefault(s => string.Equals(s.Code, code, StringComparison.OrdinalIgnoreCase));

        /// <summary>Bu uzantıyla kaydedilebilecek türler (parça: P, L, W, S, T; montaj: A, M, H).</summary>
        public IEnumerable<NamingOption> TypesFor(string extension)
        {
            var ext = (extension ?? string.Empty).TrimStart('.');
            return Types.Where(t => string.IsNullOrEmpty(ext) || string.IsNullOrEmpty(t.Extension) ||
                                    string.Equals(t.Extension.TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase));
        }

        private static NamingOption? Find(IEnumerable<NamingOption> list, string code) =>
            list.FirstOrDefault(o => string.Equals(o.Code, code, StringComparison.OrdinalIgnoreCase));

        public bool IsUsable => Teams.Count > 0 && Types.Count > 0;

        /// <summary>Yön belirteçleri listesi boş geldiyse (sayfa yok) kullanılan varsayılanlar.</summary>
        public static List<NamingOption> DefaultDirections() => new List<NamingOption>
        {
            new NamingOption { Code = "FL", Description = "Front Left – Ön Sol" },
            new NamingOption { Code = "FR", Description = "Front Right – Ön Sağ" },
            new NamingOption { Code = "RL", Description = "Rear Left – Arka Sol" },
            new NamingOption { Code = "RR", Description = "Rear Right – Arka Sağ" },
            new NamingOption { Code = "F", Description = "Front – Ön" },
            new NamingOption { Code = "R", Description = "Rear – Arka" },
            new NamingOption { Code = "LH", Description = "Left Hand – Sol" },
            new NamingOption { Code = "RH", Description = "Right Hand – Sağ" },
            new NamingOption { Code = "C", Description = "Center – Orta" },
        };

        /// <summary>Yerleşik liste (şablonun ilk hali): Google Sheet'e erişilemezse kullanılır.</summary>
        public static NamingCatalog CreateDefault()
        {
            NamingOption T(string code, string en, string tr, string folder) =>
                new NamingOption { Code = code, Description = $"{en} – {tr}", Folder = folder };
            NamingOption Ty(string code, string tr, string ext, string folder, string details) =>
                new NamingOption { Code = code, Description = tr, Extension = ext, Folder = folder, Details = details };

            var c = new NamingCatalog
            {
                Source = "yerleşik liste",
                Teams =
                {
                    T("VH", "Vehicle", "Tüm Araç", "00_VH_Vehicle"),
                    T("CH", "Chassis", "Şasi", "10_CH_Chassis"),
                    T("SU", "Suspension", "Süspansiyon", "20_SU_Suspension"),
                    T("PT", "Powertrain & Drivetrain", "Güç Aktarma Organları", "30_PT_Powertrain_Drivetrain"),
                    T("EL", "Electronics", "Elektronik", "40_EL_Electronics"),
                    T("SW", "Software", "Yazılım", "50_SW_Software"),
                    T("SP", "Standard Parts", "Standart Parçalar", "99_SP_Standard_Parts"),
                },
                Types =
                {
                    Ty("P", "Parça", "SLDPRT", "01_Parts", "Tek parça (talaşlı, sac, baskı vb.)"),
                    Ty("A", "Assembly / Subassembly", "SLDASM", "02_Subassemblies", "Tüm assembly ve subassembly'ler. Master hariç."),
                    Ty("M", "Master (top assembly)", "SLDASM", "00_Master", "Alt takımın en üst assembly'si. Alt takım başına bir tane, alt sistem GN."),
                    Ty("L", "Layout / Skeleton", "SLDPRT", "00_Master", "Hardpoint, paketleme, iskelet modeli."),
                    Ty("W", "Kaynaklı yapı", "SLDPRT", "01_Parts", "Weldment parçaları (şasi çerçevesi vb.)."),
                    Ty("S", "Sac parça", "SLDPRT", "01_Parts", "Lazer kesim + büküm parçalar."),
                    Ty("H", "Kablo demeti", "SLDASM", "02_Subassemblies", "Elektrik demeti modelleri."),
                    Ty("T", "Fikstür / takım", "SLDPRT", "01_Parts", "Kaynak fikstürü, üretim aparatı."),
                },
                Directions = DefaultDirections()
            };
            void S(string team, params string[] pairs)
            {
                for (int i = 0; i + 1 < pairs.Length; i += 2)
                    c.Subsystems.Add(new NamingOption { Team = team, Code = pairs[i], Description = pairs[i + 1] });
            }
            S("VH", "GN", "General – Genel / Tüm Araç", "PK", "Packaging – Paketleme / Yerleşim", "WC", "WeightCG – Ağırlık ve Ağırlık Merkezi");
            S("CH", "GN", "General – Genel", "FR", "MainFrame – Ana Çerçeve", "FB", "FrontBulkhead – Ön Bulkhead",
                "IA", "ImpactAttenuator – Darbe Sönümleyici", "AP", "AntiIntrusion – Anti-Intrusion Plakası", "RH", "RollHoops – Roll Hoop'lar",
                "SI", "SideImpact – Yan Darbe Yapısı", "FL", "FloorUndertray – Zemin / Alt Panel", "FW", "Firewall – Ateş Duvarı",
                "SE", "Seat – Koltuk", "HR", "HarnessMounts – Emniyet Kemeri Bağlantıları", "PD", "PedalBox – Pedal Grubu",
                "CK", "Cockpit – Kokpit", "MT", "MountsBrackets – Bağlantı Braketleri", "BD", "Bodywork – Gövde Kaplama");
            S("SU", "GN", "General – Genel", "FC", "FrontCorner – Ön Köşe", "RC", "RearCorner – Arka Köşe", "HB", "HubsBearings – Hub ve Rulmanlar",
                "PL", "PushrodRocker – Pushrod/Pullrod ve Rocker", "SD", "SpringDamper – Yay ve Amortisör", "AR", "AntiRollBar – Viraj Dengeleme Çubuğu",
                "ST", "Steering – Direksiyon", "WH", "WheelsTires – Jant ve Lastik", "BR", "Brakes – Fren Sistemi", "KN", "Kinematics – Kinematik / Analiz");
            S("PT", "GN", "General – Genel", "EN", "Engine – Motor", "EM", "EngineMounts – Motor Bağlantıları", "IN", "IntakeRestrictor – Emme ve Restriktör",
                "EX", "Exhaust – Egzoz", "FU", "FuelSystem – Yakıt Sistemi", "CL", "Cooling – Soğutma", "LU", "Lubrication – Yağlama",
                "TR", "Transmission – Şanzıman", "CS", "ClutchShift – Debriyaj ve Vites", "CD", "ChainDrive – Zincir Tahriki",
                "DF", "Differential – Diferansiyel", "DS", "Driveshafts – Aks ve Mafsallar");
            S("EL", "GN", "General – Genel", "BT", "Battery – Akü", "HN", "Harness – Kablo Demeti", "PW", "PowerDistribution – Güç Dağıtımı",
                "EC", "ECU – ECU / Motor Yönetimi", "SN", "Sensors – Sensörler", "DP", "Display – Gösterge (Donanım)", "LG", "Lighting – Aydınlatma",
                "SC", "SafetyCircuit – Güvenlik Devresi", "CN", "CAN – İletişim / CAN", "AT", "Actuators – Aktüatörler",
                "SM", "StarterAlternator – Marş ve Alternatör", "DL", "DataLogger – Veri Kaydedici (Donanım)", "TM", "Telemetry – Telemetri (Donanım)");
            S("SW", "GN", "General – Genel", "FM", "Firmware – Firmware", "DQ", "DAQ – Veri Toplama", "DB", "DashboardUI – Gösterge Arayüzü",
                "TL", "TelemetrySW – Telemetri Yazılımı", "CO", "Control – Kontrol Algoritmaları", "CB", "Calibration – Kalibrasyon / Haritalar",
                "PP", "PostProcessing – Analiz ve Post-processing", "TS", "TestTools – Test Araçları");
            S("SP", "FA", "Fasteners – Bağlantı Elemanları", "BE", "Bearings – Rulmanlar", "RE", "RodEnds – Rot Başları", "SL", "Seals – Contalar",
                "HO", "HosesFittings – Hortum ve Rakorlar", "TU", "TubingStock – Tüp / Profil Stok", "PS", "PlateStock – Plaka / Levha Stok");
            return c;
        }
    }
}
