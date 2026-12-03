// No ATAS dependency. Licence check for "CR option key levels": `CR1.<payload>.<signature>`, base64url JSON
// payload and an ECDSA P-256 / SHA-256 signature (raw r||s) over the ASCII text `CR1.<payload>`.
// Issued by tools/atas_gex/engine/license.py; the engine verifies the same token again before serving.
using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TT.Atas.Core
{
    public sealed class LicenseInfo
    {
        public bool Valid;
        public string Reason = "";
        public string Token = "";
        public string Id = "", Name = "", Exp = "", Machine = "";
        public bool Live;
    }

    public static class License
    {
        // Public key of the issuer (research/atas-gex/license/public.json). The private key is not in the repository.
        public const string IssuerX = "8b50a4512c430a07ee333da717fbd01ce405b79d273c1641a663da715fbff0f6";
        public const string IssuerY = "aac23416cc0eda015de77eb7832df7cf2941851c01dcc2eb24f450543a480784";

        /// <summary>Stable per-user code a licence can be bound to: first 12 hex digits of SHA-256(machine|user).</summary>
        public static string MachineCode()
        {
            try
            {
                byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(Environment.MachineName + "|" + Environment.UserName));
                return Convert.ToHexString(hash, 0, 6);
            }
            catch (Exception) { return "UNKNOWN"; }
        }

        public static LicenseInfo Check(string token, string machineCode, DateTime utcNow)
        {
            return Check(token, machineCode, utcNow, IssuerX, IssuerY);
        }

        public static LicenseInfo Check(string token, string machineCode, DateTime utcNow, string publicX, string publicY)
        {
            var info = new LicenseInfo { Token = (token ?? "").Trim() };
            try
            {
                if (info.Token.Length == 0) { info.Reason = "未填写许可"; return info; }
                string[] parts = info.Token.Split('.');
                if (parts.Length != 3 || parts[0] != "CR1") { info.Reason = "许可格式无效"; return info; }
                byte[] signature = FromBase64Url(parts[2]);
                var key = new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint { X = Convert.FromHexString(publicX), Y = Convert.FromHexString(publicY) },
                };
                using (ECDsa ecdsa = ECDsa.Create(key))
                {
                    if (signature.Length != 64
                        || !ecdsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature, HashAlgorithmName.SHA256))
                    { info.Reason = "许可签名无效"; return info; }
                }
                using (JsonDocument doc = JsonDocument.Parse(FromBase64Url(parts[1])))
                {
                    JsonElement root = doc.RootElement;
                    info.Id = Text(root, "id");
                    info.Name = Text(root, "name");
                    info.Exp = Text(root, "exp");
                    info.Machine = Text(root, "machine").ToUpperInvariant();
                    info.Live = root.TryGetProperty("live", out JsonElement live) && live.ValueKind == JsonValueKind.True;
                }
                // exp is the last valid UTC day.
                if (string.CompareOrdinal(info.Exp, utcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) < 0)
                { info.Reason = "许可已于 " + info.Exp + " 到期"; return info; }
                if (info.Machine.Length > 0 && !string.Equals(info.Machine, (machineCode ?? "").ToUpperInvariant(), StringComparison.Ordinal))
                { info.Reason = "许可绑定了另一台机器"; return info; }
                info.Valid = true;
                return info;
            }
            catch (Exception)
            {
                info.Valid = false;
                info.Reason = "许可格式无效";
                return info;
            }
        }

        private static string Text(JsonElement root, string name)
        {
            return root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
        }

        private static byte[] FromBase64Url(string text)
        {
            string s = text.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        }
    }
}
