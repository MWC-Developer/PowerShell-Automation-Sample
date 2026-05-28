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

namespace PowerShell_Automation_Sample
{
    using System.Security.Cryptography.X509Certificates;

    public enum AuthenticationMode
    {
        LoggedOnUser,
        SpecifiedCredentials,
        Certificate
    }

    /// <summary>
    /// Carries the authentication / connection inputs captured from the
    /// Configuration tab on <see cref="MainWindow"/> through to
    /// <see cref="PowerShellHelper"/> when building a <c>WSManConnectionInfo</c>.
    /// </summary>
    public class ConnectionSettings
    {
        /// <summary>
        /// When <c>true</c>, open a remote WSMan runspace against
        /// <see cref="Url"/> using <see cref="ConfigurationName"/>. May be
        /// combined with <see cref="LoadExchangeOnline"/> and/or
        /// <see cref="LoadSharePointOnline"/>; in that case the remote
        /// session is imported into the local module-hosting runspace.
        /// </summary>
        public bool UsePowerShellUrl { get; set; }

        public string? Url { get; set; }

        /// <summary>
        /// PowerShell session configuration name (maps to the
        /// <c>-ConfigurationName</c> parameter / <c>WSManConnectionInfo.ShellUri</c>).
        /// Only meaningful when <see cref="UsePowerShellUrl"/> is <c>true</c>.
        /// Defaults to <c>Microsoft.Exchange</c>.
        /// </summary>
        public string? ConfigurationName { get; set; } = "Microsoft.Exchange";

        public bool LoadExchangeOnline { get; set; }

        /// <summary>
        /// When <c>true</c>, the module-hosting runspace is created
        /// out-of-process via
        /// <see cref="RunspaceFactory.CreateOutOfProcessRunspace(System.Management.Automation.Runspaces.TypeTable)"/>
        /// � i.e. inside a child <c>pwsh.exe</c> rather than in-process
        /// inside the host. Recommended workaround for the
        /// ExchangeOnlineManagement module's known memory leak: any memory
        /// the module accumulates lives in the child process and is fully
        /// released when the runspace is disposed (the child <c>pwsh.exe</c>
        /// exits with it), instead of growing the host's working set across
        /// reconnects.
        /// </summary>
        public bool UseOutOfProcessRunspace { get; set; }

        /// <summary>
        /// Use device code authentication for <c>Connect-ExchangeOnline</c>.
        /// Maps to the cmdlet's <c>-Device</c> switch. When <c>true</c>, the
        /// other authentication settings (<see cref="AuthMode"/>,
        /// <see cref="Username"/>/<see cref="Password"/>, certificate inputs)
        /// are ignored for Exchange Online — the user is shown a URL and a
        /// short code (via the Output tab) and completes sign-in in any
        /// browser. This avoids MSAL/WAM's window-handle requirement and is
        /// the recommended option for cross-platform hosts (Linux/macOS) or
        /// any environment without an interactive broker UI.
        /// </summary>
        public bool ExchangeOnlineUseDeviceAuth { get; set; }

        public bool LoadSharePointOnline { get; set; }

        /// <summary>
        /// SharePoint Online admin / tenant URL. Only meaningful when
        /// <see cref="LoadSharePointOnline"/> is <c>true</c>.
        /// </summary>
        public string? SPOUrl { get; set; }

        /// <summary>
        /// When <c>true</c>, import the <c>MicrosoftTeams</c> module and
        /// invoke <c>Connect-MicrosoftTeams</c>.
        /// </summary>
        public bool LoadMicrosoftTeams { get; set; }

        /// <summary>
        /// When <c>true</c>, import the Microsoft Entra PowerShell module
        /// (<c>Microsoft.Entra</c>) and invoke <c>Connect-Entra</c>.
        /// </summary>
        public bool LoadEntraID { get; set; }

        /// <summary>
        /// When <c>true</c>, import the <c>AIPService</c> module and invoke
        /// <c>Connect-AipService</c>.
        /// </summary>
        public bool LoadAzureInformationProtection { get; set; }

        public AuthenticationMode AuthMode { get; set; } = AuthenticationMode.LoggedOnUser;

        // Used when AuthMode == SpecifiedCredentials
        public string? Username { get; set; }
        public string? Password { get; set; }

        // Used when AuthMode == Certificate
        /// <summary>
        /// Fully-resolved certificate selected on the Configuration tab,
        /// either picked from <c>CurrentUser\My</c> or loaded from a file
        /// on disk. <see cref="PowerShellHelper"/> reads its
        /// <c>Thumbprint</c> for cmdlets like
        /// <c>Connect-ExchangeOnline -CertificateThumbprint</c> and passes
        /// the object itself to cmdlets like
        /// <c>Connect-SPOService -Certificate</c>.
        /// </summary>
        public X509Certificate2? Certificate { get; set; }

        /// <summary>
        /// Azure AD application (client) ID used for certificate-based
        /// authentication. Required by <c>Connect-ExchangeOnline -AppID</c>
        /// and <c>Connect-SPOService -ClientId</c> when
        /// <see cref="AuthMode"/> is <see cref="AuthenticationMode.Certificate"/>.
        /// </summary>
        public string? AppID { get; set; }

        /// <summary>
        /// Tenant identifier used for certificate-based authentication.
        /// For Exchange Online this is the organization domain
        /// (e.g. <c>contoso.onmicrosoft.com</c>) passed via
        /// <c>Connect-ExchangeOnline -Organization</c>; for SharePoint
        /// Online it is the tenant id passed via
        /// <c>Connect-SPOService -TenantId</c>.
        /// </summary>
        public string? Organization { get; set; }
    }
}
