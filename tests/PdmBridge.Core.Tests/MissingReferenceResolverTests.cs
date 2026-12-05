using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class MissingReferenceResolverTests
    {
        private const string Root = @"C:\MEF_FS\PDM_VAULT";

        private static VaultFile[] Files(params string[] paths) =>
            paths.Select(p => new VaultFile { RelativePath = p }).ToArray();

        private static string? Resolve(string missing, VaultFile[] files, out string reason) =>
            MissingReferenceResolver.Resolve(missing, Root, VaultConfig.CreateDefault("MEF27"), files, _ => true, out reason);

        [Fact]
        public void MovedPart_IsFoundByName()
        {
            var files = Files("MEF27/20_SU_Suspension/01_Parts/pim.SLDPRT", "MEF27/10_CH_Chassis/01_Parts/plaka.SLDPRT");
            Assert.Equal("MEF27/20_SU_Suspension/01_Parts/pim.SLDPRT",
                Resolve(@"C:\MEF_FS\PDM_VAULT\MEF27\Chassis\Parts\PIM.sldprt", files, out _));
        }

        [Fact]
        public void SameNameTwice_IsNotGuessed()
        {
            var files = Files("MEF27/20_SU_Suspension/01_Parts/pim.SLDPRT", "MEF27/10_CH_Chassis/01_Parts/pim.SLDPRT");
            Assert.Null(Resolve(@"C:\MEF_FS\PDM_VAULT\MEF27\Chassis\Parts\pim.SLDPRT", files, out var reason));
            Assert.Contains("2 dosya", reason);
        }

        [Theory]
        [InlineData(@"D:\Eski\pim.SLDPRT", "kasa dışında")]
        [InlineData(@"C:\MEF_FS\PDM_VAULT\MEF27\x\yok.SLDPRT", "dosya yok")]
        public void OutsideVaultOrUnknown_IsNotResolved(string missing, string expected)
        {
            var files = Files("MEF27/20_SU_Suspension/01_Parts/pim.SLDPRT");
            Assert.Null(Resolve(missing, files, out var reason));
            Assert.Contains(expected, reason);
        }

        [Fact]
        public void ArchiveAndTrashCopies_AreIgnored()
        {
            var files = Files("MEF27/20_SU_Suspension/01_Parts/pim.SLDPRT",
                "MEF27/20_SU_Suspension/_Versiyonlar/01_Parts/pim.SLDPRT/v001_R00/pim.SLDPRT",
                ".pdmtrash/20261205/MEF27/Chassis/Parts/pim.SLDPRT");
            Assert.Equal("MEF27/20_SU_Suspension/01_Parts/pim.SLDPRT",
                Resolve(@"C:\MEF_FS\PDM_VAULT\MEF27\Chassis\Parts\pim.SLDPRT", files, out _));
        }

        [Fact]
        public void NotYetDownloaded_IsNotResolved()
        {
            var files = Files("MEF27/20_SU_Suspension/01_Parts/pim.SLDPRT");
            Assert.Null(MissingReferenceResolver.Resolve(@"C:\MEF_FS\PDM_VAULT\MEF27\Chassis\Parts\pim.SLDPRT", Root,
                VaultConfig.CreateDefault("MEF27"), files, _ => false, out var reason));
            Assert.Contains("inmemiş", reason);
        }
    }
}
