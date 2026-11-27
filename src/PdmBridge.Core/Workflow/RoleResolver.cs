using System;
using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;

namespace PdmBridge.Core.Workflow
{
    public sealed class RoleResolver
    {
        private readonly VaultConfig _config;
        private readonly VaultPathResolver _pathResolver;

        public RoleResolver(VaultConfig config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _pathResolver = new VaultPathResolver(_config);
        }

        public bool IsAdmin(string email)
        {
            if (string.IsNullOrWhiteSpace(email))
                return false;

            return _config.Admins.Any(a => string.Equals(a?.Trim(), email.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        public UserRole GetRoleForPath(string email, string relativePath)
        {
            if (IsAdmin(email))
                return UserRole.Admin;

            var match = _pathResolver.MatchSubteam(relativePath);
            if (match.SubteamName != null &&
                _config.Subteams.TryGetValue(match.SubteamName, out var subCfg))
            {
                if (subCfg.Reviewers.Any(r => string.Equals(r?.Trim(), email?.Trim(), StringComparison.OrdinalIgnoreCase)))
                    return UserRole.Reviewer;
            }

            return UserRole.Designer;
        }
    }
}
