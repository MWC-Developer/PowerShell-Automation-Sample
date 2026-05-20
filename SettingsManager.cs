/*
 * By David Barrett, Microsoft Ltd. Use at your own risk.  No warranties are given.
 * 
 * 
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
 * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
 * THE SOFTWARE.
 * */

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PowerShell_Automation_Sample
{
    /// <summary>
    /// Persists <see cref="AppSettings"/> to a file next to the application
    /// binary, encrypted with Windows DPAPI (<see cref="DataProtectionScope.CurrentUser"/>).
    /// The file can therefore only be decrypted by the same Windows user
    /// account on the same machine, and an app-specific entropy value
    /// further scopes the ciphertext to this application.
    /// </summary>
    internal static class SettingsManager
    {
        /// <summary>
        /// Absolute path of the encrypted settings file. Kept alongside the
        /// app's executable so the user doesn't have to hunt for it (and so
        /// it's trivially portable with the install).
        /// </summary>
        public static string SettingsFilePath { get; } =
            Path.Combine(AppContext.BaseDirectory, "settings.dat");

        /// <summary>
        /// Optional entropy mixed into the DPAPI blob. Prevents another
        /// application running as the same user from decrypting our
        /// settings file just by handing it to <c>ProtectedData.Unprotect</c>
        /// without also knowing this value.
        /// </summary>
        private static readonly byte[] s_entropy = Encoding.UTF8.GetBytes(
            "PowerShell Automation Sample/settings/v1");

        /// <summary>
        /// DPAPI is a Windows-only API. On other operating systems we
        /// refuse to read or write the settings file rather than fall back
        /// to plaintext, which would silently break the "stored securely"
        /// promise.
        /// </summary>
        public static bool IsSupported { get; } = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        public static bool FileExists() => File.Exists(SettingsFilePath);

        /// <summary>
        /// Attempt to load and decrypt the settings file. Returns
        /// <c>null</c> if the file is missing, the platform doesn't
        /// support DPAPI, or the file is corrupt / unreadable. In the
        /// failure cases <paramref name="error"/> carries a short message
        /// suitable for the Automation log.
        /// </summary>
        public static AppSettings? TryLoad(out string? error)
        {
            error = null;

            if (!FileExists())
            {
                return null;
            }

            if (!IsSupported)
            {
                error = "Encrypted settings are only supported on Windows.";
                return null;
            }

            try
            {
                byte[] encrypted = File.ReadAllBytes(SettingsFilePath);
                byte[] plain = Unprotect(encrypted);
                return JsonSerializer.Deserialize<AppSettings>(plain);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        /// <summary>
        /// Encrypt and write <paramref name="settings"/>. Returns
        /// <c>false</c> with <paramref name="error"/> set on any IO,
        /// serialization, or DPAPI failure so the caller can surface it
        /// to the user without crashing.
        /// </summary>
        public static bool TrySave(AppSettings settings, out string? error)
        {
            error = null;

            if (!IsSupported)
            {
                error = "Encrypted settings are only supported on Windows.";
                return false;
            }

            try
            {
                byte[] plain = JsonSerializer.SerializeToUtf8Bytes(settings);
                byte[] encrypted = Protect(plain);
                File.WriteAllBytes(SettingsFilePath, encrypted);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Delete the settings file. Used when the user clears the
        /// "Remember settings" checkbox so opting out actually removes the
        /// previously persisted (and potentially sensitive) data.
        /// </summary>
        public static bool TryDelete(out string? error)
        {
            error = null;

            try
            {
                if (File.Exists(SettingsFilePath))
                {
                    File.Delete(SettingsFilePath);
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        [SupportedOSPlatform("windows")]
        private static byte[] Protect(byte[] plain)
            => ProtectedData.Protect(plain, s_entropy, DataProtectionScope.CurrentUser);

        [SupportedOSPlatform("windows")]
        private static byte[] Unprotect(byte[] encrypted)
            => ProtectedData.Unprotect(encrypted, s_entropy, DataProtectionScope.CurrentUser);
    }
}
