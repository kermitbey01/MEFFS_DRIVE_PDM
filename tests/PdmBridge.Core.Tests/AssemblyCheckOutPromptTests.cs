using System.Collections.Generic;
using PdmBridge.Ipc;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class AssemblyCheckOutPromptTests
    {
        private static IpcFileStatusDto St(string rel, string fileId = "id", bool mine = false, bool other = false, string owner = "") =>
            new IpcFileStatusDto
            {
                RelativePath = rel,
                FullLocalPath = @"C:\Vault\" + rel.Replace('/', '\\'),
                FileId = fileId,
                IsLockedByMe = mine,
                IsLockedByOther = other,
                LockOwnerDisplayName = owner
            };

        [Theory]
        [InlineData(@"C:\a\Montaj.SLDASM", true)]
        [InlineData("x/y.sldasm", true)]
        [InlineData("x/y.SLDPRT", false)]
        [InlineData("", false)]
        public void IsAssemblyPath_ByExtension(string path, bool expected) =>
            Assert.Equal(expected, AssemblyCheckOutPrompt.IsAssemblyPath(path));

        [Fact]
        public void Candidates_SkipNotInVault_Locked_AlreadySelected_AndDuplicates()
        {
            var children = new List<IpcFileStatusDto>
            {
                St("P/Plaka.SLDPRT"),
                St("P/Plaka.SLDPRT"),                 // tekrar (alt montajda da var)
                St("P/Yeni.SLDPRT", fileId: ""),      // henüz check-in yapılmamış
                St("P/Bende.SLDPRT", mine: true),
                St("P/Ali.SLDPRT", other: true, owner: "Ali"),
                St("S/Alt.SLDASM"),                   // kullanıcı zaten seçmiş (tam yol ile)
                St("P/Pim.SLDPRT")
            };

            var result = AssemblyCheckOutPrompt.Candidates(children, new[] { "S/Top.SLDASM", @"C:\Vault\S\Alt.SLDASM" });

            Assert.Equal(new[] { "P/Plaka.SLDPRT", "P/Pim.SLDPRT" }, result.ConvertAll(r => r.RelativePath));
            Assert.Single(AssemblyCheckOutPrompt.LockedByOthers(children));
        }

        [Fact]
        public void BuildMessage_ListsCandidatesAndLockedOnes()
        {
            var text = AssemblyCheckOutPrompt.BuildMessage(
                new[] { "S/Top.SLDASM" },
                new[] { St("P/Plaka.SLDPRT") },
                new[] { St("P/Ali.SLDPRT", other: true, owner: "Ali") });

            Assert.Contains("Top.SLDASM check-out edilecek", text);
            Assert.Contains("Parçaları düzenlemek istiyorsanız onları da check-out etmeniz gerekir.", text);
            Assert.Contains("• Plaka.SLDPRT", text);
            Assert.Contains("Ali.SLDPRT — Ali", text);
        }
    }
}
