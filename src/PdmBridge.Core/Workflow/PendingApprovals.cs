using System;
using System.Collections.Generic;
using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;

namespace PdmBridge.Core.Workflow
{
    /// <summary>
    /// "Bekleyen Onaylar": Kontrolde durumundaki, bu kullanıcının onaylayabileceği dosyalar. Yönetici tüm kasayı, alt takım
    /// onaylayıcısı (Reviewers) yalnızca kendi alt takımlarının dosyalarını görür. Asıl yetki denetimi yine onay anında
    /// <see cref="WorkflowEngine"/> tarafından yapılır; bu liste yalnızca gösterim içindir.
    /// </summary>
    public static class PendingApprovals
    {
        /// <summary>Kullanıcı yönetici ya da en az bir alt takımın onaylayıcısı mı (düğme bu durumda görünür).</summary>
        public static bool CanApproveAnything(VaultConfig config, string email)
        {
            if (config == null || string.IsNullOrWhiteSpace(email))
                return false;
            if (new RoleResolver(config).IsAdmin(email))
                return true;
            return config.Subteams.Values.Any(s => s.Reviewers.Any(r =>
                string.Equals(r?.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>Onay bekleyen ve bu kullanıcının onaylayabileceği dosyalar (yola göre sıralı).</summary>
        public static List<VaultFile> For(IEnumerable<VaultFile> files, VaultConfig config, string email)
        {
            if (!CanApproveAnything(config, email))
                return new List<VaultFile>();
            var roles = new RoleResolver(config);
            return files
                .Where(f => !string.IsNullOrEmpty(f.FileId) && f.State == WorkflowState.Kontrolde)
                .Where(f => roles.GetRoleForPath(email, f.RelativePath) != UserRole.Designer)
                .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}
