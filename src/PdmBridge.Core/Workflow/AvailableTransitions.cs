using System;
using System.Collections.Generic;
using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;

namespace PdmBridge.Core.Workflow
{
    /// <summary>
    /// Durum / Onay penceresinde gösterilecek işlemler: seçili dosyaların hepsinde, kullanıcının o dosyadaki yetkisiyle
    /// yapılabilecek olanlar. Kural <see cref="WorkflowEngine.IsTransitionAllowed"/> ile aynıdır (yönetici için akış dışı
    /// geçişler dahil).
    /// </summary>
    public static class AvailableTransitions
    {
        /// <summary>Pencerede gösterilme sırası.</summary>
        public static readonly IReadOnlyList<WorkflowAction> Order = new[]
        {
            WorkflowAction.SubmitForReview,
            WorkflowAction.Approve,
            WorkflowAction.Reject,
            WorkflowAction.StartNewRevision,
            WorkflowAction.MarkObsolete,
            WorkflowAction.RestoreToWork
        };

        public static List<WorkflowAction> For(IReadOnlyCollection<VaultFile> files, VaultConfig config, string email)
        {
            if (files == null || files.Count == 0)
                return new List<WorkflowAction>();
            var fileRoles = Roles(files, config, email);
            return Order
                .Where(a => fileRoles.All(fr => WorkflowEngine.IsTransitionAllowed(fr.State, a, fr.Role)))
                .ToList();
        }

        /// <summary>
        /// İşlem seçili dosyalardan en az birinde normal akışın dışında mı (yönetici yetkisiyle; pencerede uyarı ve zorunlu
        /// gerekçe gerekir).
        /// </summary>
        public static bool IsRuleOverride(IReadOnlyCollection<VaultFile> files, WorkflowAction action, VaultConfig config, string email) =>
            Roles(files, config, email).Any(fr => WorkflowEngine.IsRuleOverride(fr.State, action, fr.Role));

        private static List<(WorkflowState State, UserRole Role)> Roles(IEnumerable<VaultFile> files, VaultConfig config, string email)
        {
            var roles = new RoleResolver(config);
            return files.Select(f => (f.State, roles.GetRoleForPath(email, f.RelativePath))).ToList();
        }

        /// <summary>Hiçbir işlem çıkmadığında kullanıcıya nedenini anlatan metin.</summary>
        public static string ExplainNone(IReadOnlyCollection<VaultFile> files, VaultConfig config, string email)
        {
            var states = files.Select(f => f.State).Distinct().ToList();
            if (states.Count > 1)
            {
                return "Seçili dosyalar farklı durumlarda (" + string.Join(", ", states.Select(s => s.ToDisplayText())) +
                       "); hepsine birden uygulanabilecek bir işlem yok. Aynı durumdaki dosyaları birlikte seçin.";
            }

            var roles = new RoleResolver(config);
            bool approver = files.All(f => roles.GetRoleForPath(email, f.RelativePath) != UserRole.Designer);
            switch (states[0])
            {
                case WorkflowState.Kontrolde:
                    return approver
                        ? "Bu dosyalar için yapabileceğiniz bir işlem yok."
                        : "Dosya kontrolde: alt takım onaylayıcısının ya da yöneticinin onayını/reddini bekliyor. " +
                          "Sizin yapabileceğiniz bir işlem yok.";
                case WorkflowState.Onaylandi:
                    return "Dosya onaylı. Değiştirmek için alt takım onaylayıcısının ya da yöneticinin \"Yeni Revizyon Başlat\" " +
                           "yapması gerekiyor.";
                case WorkflowState.Iptal:
                    return "Dosya iptal edilmiş. Yalnızca yönetici \"İptalden Çalışmaya Geri Al\" yapabilir.";
                default:
                    return "Bu dosyalar için yapabileceğiniz bir işlem yok.";
            }
        }
    }
}
