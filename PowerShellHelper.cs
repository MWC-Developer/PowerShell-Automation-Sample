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
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Linq;
using Microsoft.PowerShell;

namespace PowerShell_Automation_Sample
{
    class PowerShellHelper
    {
        private readonly Action<string>? _logOutput;
        private readonly Action<string>? _logError;
        private readonly Action<string>? _logVerbose;
        private readonly Action<string>? _logAutomation;

        // Tracks the PowerShell instance currently executing inside
        // InvokeAndReport so callers (e.g. the UI on window close) can stop a
        // long-running, blocking pipeline such as Connect-ExchangeOnline -Device
        // sitting in MSAL's device-code polling loop. Without this the process
        // can't exit cleanly because the SDK pipeline thread is still in a
        // synchronous HTTP wait.
        private PowerShell? _activePowerShell;
        private readonly object _activePowerShellLock = new object();

        /// <summary>
        /// HWND of the host application's main window. When set on Windows,
        /// the hidden console allocated by
        /// <see cref="EnsureBrokerParentWindow"/> is made an owned window of
        /// this HWND so that the MSAL/WAM sign-in dialog (which parents to
        /// the console) inherits the correct Z-order group and appears above
        /// the main application window instead of behind it on reconnect.
        /// </summary>
        public IntPtr OwnerWindowHandle { get; set; }

        public PowerShellHelper(
            Action<string>? logOutput = null,
            Action<string>? logError = null,
            Action<string>? logVerbose = null,
            Action<string>? logAutomation = null)
        {
            _logOutput = logOutput;
            _logError = logError;
            _logVerbose = logVerbose;
            _logAutomation = logAutomation;
        }

        private void LogError(string message) => _logError?.Invoke(message);

        private void LogOutput(string message) => _logOutput?.Invoke(message);

        private void LogVerbose(string message) => _logVerbose?.Invoke(message);

        /// <summary>
        /// Application-side diagnostic log. Use this for messages produced by
        /// this host (module preload, MSAL/WAM broker setup, validation,
        /// PSModulePath fix-up, etc.). Output that originates from the
        /// PowerShell runspace itself (Streams.Error/Verbose/Information and
        /// PSObject results) should keep using
        /// <see cref="LogError"/>/<see cref="LogVerbose"/>/<see cref="LogOutput"/>
        /// so it lands in the Errors/Verbose/Output tabs.
        /// <para/>
        /// Messages are guaranteed to be terminated with
        /// <see cref="Environment.NewLine"/> (one is appended if missing) so
        /// call-sites don't have to remember to do it themselves, and writes
        /// go exclusively to the Automation sink — they are never redirected
        /// to the Verbose tab if the Automation sink isn't wired up.
        /// </summary>
        private void LogAutomation(string message)
        {
            if (_logAutomation is null)
                return;

            if (string.IsNullOrEmpty(message))
            {
                _logAutomation(Environment.NewLine);
                return;
            }

            if (!message.EndsWith(Environment.NewLine, StringComparison.Ordinal))
                message += Environment.NewLine;

            _logAutomation(message);
        }

        /// <summary>
        /// Execute an arbitrary PowerShell script against an already-open
        /// runspace and stream the resulting Output / Errors / Verbose /
        /// Information records to the configured log sinks via
        /// <see cref="InvokeAndReport"/>.
        /// </summary>
        /// <param name="runspace">An open runspace (e.g. the one returned by
        /// <see cref="ConnectWithLocalPowerShell"/> or
        /// <see cref="ConnectToRemotePowerShell"/>).</param>
        /// <param name="script">The PowerShell script text to run.</param>
        /// <returns>The collection of result objects, or <c>null</c> when the
        /// runspace is missing/closed or the script is empty.</returns>
        public Collection<PSObject>? RunScript(Runspace? runspace, string? script)
        {
            if (runspace is null || runspace.RunspaceStateInfo.State != RunspaceState.Opened)
            {
                LogAutomation($"Cannot run script: runspace is not open.{Environment.NewLine}");
                return null;
            }

            if (string.IsNullOrWhiteSpace(script))
            {
                LogAutomation($"Cannot run script: the editor is empty.{Environment.NewLine}");
                return null;
            }

            using PowerShell powershell = PowerShell.Create();
            powershell.Runspace = runspace;
            powershell.AddScript(script);
            return InvokeAndReport(powershell);
        }

        /// <summary>
        /// Invoke the PowerShell command/script and write the streams to the UI
        /// </summary>
        /// <param name="powershell">PowerShell object to invoke</param>
        /// <param name="ErrorsOnly">If true, only errors and output will be displayed (default is false)</param>
        Collection<PSObject> InvokeAndReport(PowerShell powershell, bool ErrorsOnly = false)
        {
            Collection<PSObject> result = null;

            // Subscribe to the data streams BEFORE invoking so records (most
            // importantly Information records, which is where
            // Connect-ExchangeOnline -Device writes the device-code URL and
            // user code) are surfaced to the UI in real time. Reading the
            // streams only after Invoke() returns means the user would never
            // see the device prompt while MSAL sits in its polling loop
            // waiting for them to complete sign-in, so the connection appears
            // to hang.
            int errorIndex = 0;
            int verboseIndex = 0;
            int informationIndex = 0;

            void OnErrorAdded(object? sender, DataAddedEventArgs e)
            {
                PSDataCollection<ErrorRecord> collection = (PSDataCollection<ErrorRecord>)sender!;
                for (; errorIndex < collection.Count; errorIndex++)
                {
                    ErrorRecord record = collection[errorIndex];
                    LogError(record.Exception?.ToString() ?? record.ToString());
                }
            }

            void OnVerboseAdded(object? sender, DataAddedEventArgs e)
            {
                PSDataCollection<VerboseRecord> collection = (PSDataCollection<VerboseRecord>)sender!;
                for (; verboseIndex < collection.Count; verboseIndex++)
                {
                    LogVerbose($"{collection[verboseIndex].Message}{Environment.NewLine}");
                }
            }

            void OnInformationAdded(object? sender, DataAddedEventArgs e)
            {
                PSDataCollection<InformationRecord> collection = (PSDataCollection<InformationRecord>)sender!;
                for (; informationIndex < collection.Count; informationIndex++)
                {
                    LogOutput($"{collection[informationIndex].MessageData}{Environment.NewLine}");
                }
            }

            powershell.Streams.Error.DataAdded += OnErrorAdded;
            powershell.Streams.Verbose.DataAdded += OnVerboseAdded;
            powershell.Streams.Information.DataAdded += OnInformationAdded;

            lock (_activePowerShellLock)
            {
                _activePowerShell = powershell;
            }

            // Redirect Console.Out / Console.Error to the UI for the lifetime
            // of this invocation. Connect-ExchangeOnline -Device delegates to
            // Microsoft.Exchange.Management.AdminApiProvider.MSALTokenProvider
            // .GetTokenForWebApiUsingDeviceCodeFlowAsync, whose MSAL device
            // code callback writes the prompt (URL + user code) via
            // System.Console.WriteLine — bypassing PowerShell streams and our
            // custom PSHost entirely. In a WinExe with no console attached
            // Console.Out is TextWriter.Null, so the prompt vanishes and the
            // user sees no auth at all.
            TextWriter previousOut = Console.Out;
            TextWriter previousError = Console.Error;
            ActionTextWriter capturedOut = new ActionTextWriter(LogOutput);
            ActionTextWriter capturedError = new ActionTextWriter(LogError);
            Console.SetOut(capturedOut);
            Console.SetError(capturedError);

            try
            {
                try
                {
                    result = powershell.Invoke();
                }
                catch (CommandNotFoundException ex)
                {
                    // This error occurs if the Exchange Online Management module was not loaded
                    LogError(ex.Message);
                }
                catch (PipelineStoppedException)
                {
                    // The pipeline was deliberately stopped (e.g. window closing
                    // while Connect-ExchangeOnline -Device was waiting for the
                    // user). Treat as a clean cancellation.
                    LogAutomation($"PowerShell pipeline was stopped.{Environment.NewLine}");
                }
                catch (Exception ex)
                {
                    LogError(ex.Message);
                }

                try
                {
                    // Drain any final records that arrived between the last
                    // DataAdded event and Invoke() returning.
                    OnErrorAdded(powershell.Streams.Error, null!);
                    OnVerboseAdded(powershell.Streams.Verbose, null!);
                    OnInformationAdded(powershell.Streams.Information, null!);

                    if (!ErrorsOnly)
                    {
                        if (result != null)
                        {
                            StringBuilder propInfo = new StringBuilder();
                            foreach (PSObject obj in result)
                            {
                                string objType = obj.BaseObject.GetType().FullName;
                                if (objType.StartsWith("System.") && !objType.StartsWith("System.Management"))
                                {
                                    propInfo.AppendLine(obj.ToString());
                                }
                                else
                                {
                                    foreach (PSPropertyInfo psPropInfo in obj.Properties)
                                    {
                                        propInfo.AppendLine($"{psPropInfo.Name}: {FormatPropertyValue(psPropInfo.Value)}");
                                    }
                                    propInfo.AppendLine();
                                }
                            }
                            LogOutput(propInfo.ToString());
                        }
                    }
                }
                catch { }
            }
            finally
            {
                // Restore Console redirection before detaching stream handlers
                // so any late writes during teardown still reach the UI.
                try
                {
                    capturedOut.Flush();
                    capturedError.Flush();
                    Console.SetOut(previousOut);
                    Console.SetError(previousError);
                }
                catch { /* best effort */ }

                powershell.Streams.Error.DataAdded -= OnErrorAdded;
                powershell.Streams.Verbose.DataAdded -= OnVerboseAdded;
                powershell.Streams.Information.DataAdded -= OnInformationAdded;

                lock (_activePowerShellLock)
                {
                    if (ReferenceEquals(_activePowerShell, powershell))
                    {
                        _activePowerShell = null;
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Stop any PowerShell pipeline currently executing inside
        /// <see cref="InvokeAndReport"/>. Safe to call when nothing is running.
        /// Used at shutdown to break out of long, blocking calls such as
        /// <c>Connect-ExchangeOnline -Device</c> waiting in the MSAL device-code
        /// polling loop, so the process can exit instead of being held alive by
        /// a foreground SDK thread.
        /// </summary>
        public void CancelRunning()
        {
            PowerShell? ps;
            lock (_activePowerShellLock)
            {
                ps = _activePowerShell;
            }

            if (ps is null)
            {
                return;
            }

            try
            {
                // BeginStop is non-blocking. PowerShell.Stop() would wait for
                // the pipeline thread to actually finish, but MSAL's HTTP
                // polling inside Connect-ExchangeOnline -Device can take many
                // seconds to honour the cancellation — long enough to freeze
                // the UI thread on window close. Fire-and-forget here; the
                // process will tear the thread down on exit.
                ps.BeginStop(null, null);
            }
            catch
            {
                // Best-effort: we're tearing down.
            }
        }

        /// <summary>
        /// Disconnect any active Exchange Online session (if the
        /// <c>ExchangeOnlineManagement</c> module is currently loaded in the
        /// runspace) and then dispose the runspace. Safe to call when the
        /// runspace is null or already closed.
        /// </summary>
        /// <param name="runspace">The runspace previously returned from
        /// <see cref="ConnectToRemotePowerShell"/> or
        /// <see cref="ConnectWithLocalPowerShell"/>.</param>
        public void DisconnectRunspace(Runspace? runspace)
        {
            if (runspace is null)
            {
                return;
            }

            try
            {
                if (runspace.RunspaceStateInfo.State == RunspaceState.Opened
                    && IsExchangeOnlineModuleLoaded(runspace))
                {
                    LogAutomation($"Disconnecting Exchange Online session.{Environment.NewLine}");
                    using PowerShell disconnect = PowerShell.Create();
                    disconnect.Runspace = runspace;
                    disconnect.AddCommand("Disconnect-ExchangeOnline")
                              .AddParameter("Confirm", false);
                    InvokeAndReport(disconnect, ErrorsOnly: true);
                }
            }
            catch (Exception ex)
            {
                LogError(ex.Message);
            }
            finally
            {
                try {
                    runspace.Close();
                    runspace.Dispose();
                }
                catch (Exception ex) { LogError(ex.Message); }
                LogAutomation($"Runspace disposed.{Environment.NewLine}");
            }
            
        }

        /// <summary>
        /// Returns <c>true</c> when the <c>ExchangeOnlineManagement</c> module
        /// is currently imported into the supplied runspace.
        /// </summary>
        private bool IsExchangeOnlineModuleLoaded(Runspace runspace)
        {
            try
            {
                using PowerShell ps = PowerShell.Create();
                ps.Runspace = runspace;
                ps.AddCommand("Get-Module")
                  .AddParameter("Name", "ExchangeOnlineManagement");
                Collection<PSObject> result = ps.Invoke();
                return result is not null && result.Count > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Connect to remote runspace (for an Exchange runspace, this will be in No-Language mode, which will only allow Exchange cmdlets to run
        /// Not supported for Exchange Online
        /// </summary>
        /// <param name="settings">Connection / authentication settings collected from the Configuration tab in the UI.</param>
        internal Runspace? ConnectToRemotePowerShell(ConnectionSettings settings)
        {
            if (settings is null)
            {
                throw new ArgumentNullException(nameof(settings));
            }

            try
            {
                if (string.IsNullOrWhiteSpace(settings.Url))
                {
                    LogAutomation("PowerShell URL is required." + Environment.NewLine);
                    return null;
                }

                if (!Uri.TryCreate(settings.Url, UriKind.Absolute, out Uri? connectionUri))
                {
                    LogAutomation($"PowerShell URL '{settings.Url}' is not a valid absolute URI.{Environment.NewLine}");
                    return null;
                }

                // Set our ConnectionInfo for the remote session based on the
                // authentication option chosen in the Configuration tab.
                WSManConnectionInfo ConnInfo = new WSManConnectionInfo
                {
                    ConnectionUri = connectionUri,
                    MaximumConnectionRedirectionCount = 0,
                };

                switch (settings.AuthMode)
                {
                    case AuthenticationMode.LoggedOnUser:
                        ConnInfo.AuthenticationMechanism = AuthenticationMechanism.Default;
                        LogAutomation("Using logged-on user credentials for remote PowerShell connection." + Environment.NewLine);
                        break;

                    case AuthenticationMode.SpecifiedCredentials:
                        if (string.IsNullOrEmpty(settings.Username))
                        {
                            LogAutomation("Username is required when using specified credentials." + Environment.NewLine);
                            return null;
                        }

                        ConnInfo.Credential = BuildPSCredential(settings.Username, settings.Password);
                        ConnInfo.AuthenticationMechanism = AuthenticationMechanism.Basic;
                        LogAutomation($"Using specified credentials for user '{settings.Username}'.{Environment.NewLine}");
                        break;

                    case AuthenticationMode.Certificate:
                        string? thumbprint = settings.Certificate?.Thumbprint;
                        if (string.IsNullOrEmpty(thumbprint))
                        {
                            LogAutomation("A certificate was not selected on the Configuration tab." + Environment.NewLine);
                            return null;
                        }

                        ConnInfo.CertificateThumbprint = thumbprint;
                        LogAutomation($"Using certificate with thumbprint '{thumbprint}'.{Environment.NewLine}");
                        break;

                    default:
                        LogAutomation($"Unsupported authentication mode: {settings.AuthMode}.{Environment.NewLine}");
                        return null;
                }

                // Create the remote runspace
                LogAutomation("Creating and opening remote runspace." + Environment.NewLine);
                Runspace psRunspace = System.Management.Automation.Runspaces.RunspaceFactory.CreateRunspace(ConnInfo);
                psRunspace.Open();
                LogAutomation("Remote runspace opened." + Environment.NewLine);
                return psRunspace;
            }
            catch (Exception ex)
            {
                LogError(ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Open a remote WSMan PSSession against the URL in
        /// <paramref name="settings"/> and import its cmdlets into the
        /// supplied <paramref name="runspace"/> so they are available
        /// alongside any modules already loaded there. Used when the user
        /// combines PowerShell URL with one or more online modules in the
        /// Configuration tab.
        /// </summary>
        /// <param name="runspace">The local in-process runspace returned by
        /// <see cref="ConnectWithLocalPowerShell"/>.</param>
        /// <param name="settings">Connection / authentication inputs; only
        /// <see cref="ConnectionSettings.Url"/>,
        /// <see cref="ConnectionSettings.ConfigurationName"/>, and the
        /// authentication fields are honored here.</param>
        internal void ImportRemotePSSession(Runspace? runspace, ConnectionSettings settings)
        {
            if (runspace is null || runspace.RunspaceStateInfo.State != RunspaceState.Opened)
            {
                LogAutomation($"Cannot import PowerShell URL session: local runspace is not open.{Environment.NewLine}");
                return;
            }

            if (string.IsNullOrWhiteSpace(settings.Url))
            {
                LogAutomation($"PowerShell URL is required to import a remote session.{Environment.NewLine}");
                return;
            }

            if (!Uri.TryCreate(settings.Url, UriKind.Absolute, out _))
            {
                LogAutomation($"PowerShell URL '{settings.Url}' is not a valid absolute URI.{Environment.NewLine}");
                return;
            }

            try
            {
                LogAutomation($"Opening remote PSSession to '{settings.Url}' and importing into local runspace.{Environment.NewLine}");

                // Build a single script that:
                //   1) Opens a remote PSSession with the requested
                //      authentication.
                //   2) Imports its proxy module into the local runspace at
                //      global scope so its cmdlets are visible to user
                //      scripts (and so they survive the helper PowerShell
                //      object going out of scope).
                using PowerShell ps = PowerShell.Create();
                ps.Runspace = runspace;

                var script = new System.Text.StringBuilder();
                script.AppendLine("param($ConnectionUri, $ConfigurationName, $Credential, $AuthMode)");
                script.AppendLine("$params = @{ ConnectionUri = $ConnectionUri }");
                script.AppendLine("if ($ConfigurationName) { $params['ConfigurationName'] = $ConfigurationName }");
                script.AppendLine("if ($AuthMode -eq 'Basic') {");
                script.AppendLine("    $params['Credential']     = $Credential");
                script.AppendLine("    $params['Authentication'] = 'Basic'");
                script.AppendLine("} else {");
                script.AppendLine("    $params['Authentication'] = 'Default'");
                script.AppendLine("}");
                script.AppendLine("$session = New-PSSession @params");
                script.AppendLine("Import-Module (Import-PSSession -Session $session -AllowClobber -DisableNameChecking) -Global | Out-Null");

                ps.AddScript(script.ToString());

                ps.AddParameter("ConnectionUri", settings.Url);
                ps.AddParameter("ConfigurationName", string.IsNullOrWhiteSpace(settings.ConfigurationName)
                    ? null
                    : settings.ConfigurationName);

                if (settings.AuthMode == AuthenticationMode.SpecifiedCredentials)
                {
                    if (string.IsNullOrEmpty(settings.Username))
                    {
                        LogAutomation($"Username is required when using specified credentials.{Environment.NewLine}");
                        return;
                    }
                    ps.AddParameter("Credential", BuildPSCredential(settings.Username, settings.Password));
                    ps.AddParameter("AuthMode", "Basic");
                }
                else
                {
                    ps.AddParameter("Credential", null);
                    ps.AddParameter("AuthMode", "Default");
                }

                InvokeAndReport(ps, ErrorsOnly: true);

                if (!ps.HadErrors)
                {
                    LogAutomation($"Remote PSSession imported.{Environment.NewLine}");
                }
            }
            catch (Exception ex)
            {
                LogError(ex.Message);
            }
        }

        /// <summary>
        /// Add the authentication parameters to the connection command
        /// </summary>
        //private void AddAuthParameterForSession(PSCommand command, ConnectionSettings settings)
        //{
        //    if (settings.AuthMode == AuthenticationMode.SpecifiedCredentials)
        //        command.AddParameter("UserPrincipalName", settings.Username);            
        //    else if (settings.AuthMode == AuthenticationMode.Certificate)
        //    {
        //        // Certificate auth for EXO also requires AppId and
        //        // Organization Id e.g.
        //        // Connect-ExchangeOnline -CertificateThumbprint [Thumbprint] -AppID [AppId] -Organization [OrganisationId]
        //        string? thumbprint = settings.Certificate?.Thumbprint;
        //        if (!string.IsNullOrEmpty(thumbprint))
        //        {
        //            command.AddParameter("CertificateThumbprint", thumbprint);
        //        }

        //        command.AddParameter("AppID", settings.AppID);
        //        command.AddParameter("Organization", settings.Organization);
        //    }
        //}

        /// <summary>
        /// Create the Connect-ExchangeOnline command
        /// </summary>
        private PSCommand ConnectExchangeOnline(ConnectionSettings settings)
        {
            PSCommand command = new PSCommand();
            command.AddCommand("Connect-ExchangeOnline");

            if (settings.ExchangeOnlineUseDeviceAuth)
            {
                // Device code flow handles authentication itself — the MSAL
                // device-code callback inside the EXO module writes a sign-in
                // URL and user code directly to System.Console (bypassing
                // PowerShell streams). InvokeAndReport redirects Console.Out
                // for the duration of the call so that prompt surfaces in the
                // Output tab. Skip the other auth parameters
                // (UserPrincipalName / CertificateThumbprint / AppID /
                // Organization) since they are not used with -Device and the
                // cmdlet rejects some combinations.
                command.AddParameter("Device", true);
                LogAutomation($"Using device code authentication for Connect-ExchangeOnline.{Environment.NewLine}");
            }
            else
            {
                if (settings.AuthMode == AuthenticationMode.SpecifiedCredentials)
                    command.AddParameter("UserPrincipalName", settings.Username);
                else if (settings.AuthMode == AuthenticationMode.Certificate)
                {
                    // Certificate auth for EXO also requires AppId and
                    // Organization Id e.g.
                    // Connect-ExchangeOnline -CertificateThumbprint [Thumbprint] -AppID [AppId] -Organization [OrganisationId]
                    string? thumbprint = settings.Certificate?.Thumbprint;
                    if (!string.IsNullOrEmpty(thumbprint))
                    {
                        command.AddParameter("CertificateThumbprint", thumbprint);
                    }

                    command.AddParameter("AppID", settings.AppID);
                    command.AddParameter("Organization", settings.Organization);
                }
            }

            return command;
        }

        /// <summary>
        /// Create the Connect-SPOService command honoring the authentication
        /// mode chosen on the Configuration tab.
        ///
        /// Per the official docs, <c>Connect-SPOService -Credential</c>
        /// expects a <b>username string</b> (e.g. <c>admin@contoso.com</c>)
        /// — NOT a <see cref="PSCredential"/>. The cmdlet then prompts
        /// interactively for the password via the Windows PowerShell
        /// credential dialog. That interactive prompt does not work in the
        /// hosted SDK runspace (no host UI), so we recommend using
        /// "Logged on user" mode for SharePoint Online, which omits
        /// <c>-Credential</c> and triggers the modern-auth browser flow.
        /// </summary>
        /// <seealso href="https://learn.microsoft.com/en-us/powershell/sharepoint/sharepoint-online/connect-sharepoint-online#to-connect-with-a-user-name-and-password"/>
        private PSCommand? ConnectSPOService(ConnectionSettings settings)
        {
            if (string.IsNullOrWhiteSpace(settings.SPOUrl))
            {
                LogAutomation($"SharePoint Online URL is required.{Environment.NewLine}");
                return null;
            }

            PSCommand command = new PSCommand();
            command.AddCommand("Connect-SPOService");
            command.AddParameter("Url", settings.SPOUrl);

            switch (settings.AuthMode)
            {
                case AuthenticationMode.SpecifiedCredentials:
                    // Per the docs, -Credential takes the UPN string and
                    // the cmdlet prompts the host for the password. This
                    // path uses legacy (non-modern) auth and therefore
                    // does NOT work with MFA-enabled accounts. Do NOT
                    // combine -Credential with -ModernAuth: that mix
                    // produces "No valid OAuth 2.0 authentication
                    // session exists" because the cmdlet expects an
                    // OAuth token it never obtained.
                    if (!string.IsNullOrEmpty(settings.Username))
                    {
                        command.AddParameter("Credential", settings.Username);
                    }
                    break;

                case AuthenticationMode.Certificate:
                    // Connect-SPOService -Url https://contoso-admin.sharepoint.com -ClientId 00000000-0000-0000-0000-000000000000 -TenantId 11111111-1111-1111-1111-111111111111 -Certificate $cert
                    if (string.IsNullOrWhiteSpace(settings.AppID))
                    {
                        LogAutomation($"AppId (ClientId) is required for SharePoint Online certificate authentication.{Environment.NewLine}");
                        return null;
                    }

                    if (string.IsNullOrWhiteSpace(settings.Organization))
                    {
                        LogAutomation($"Organization (TenantId) is required for SharePoint Online certificate authentication.{Environment.NewLine}");
                        return null;
                    }

                    if (settings.Certificate is null)
                    {
                        LogAutomation($"A certificate was not selected on the Configuration tab for SharePoint Online.{Environment.NewLine}");
                        return null;
                    }

                    command.AddParameter("ClientId", settings.AppID);
                    command.AddParameter("TenantId", settings.Organization);
                    command.AddParameter("Certificate", settings.Certificate);
                    LogAutomation($"Using certificate '{settings.Certificate.Thumbprint}' for Connect-SPOService (ClientId '{settings.AppID}', TenantId '{settings.Organization}').{Environment.NewLine}");
                    break;

                case AuthenticationMode.LoggedOnUser:
                default:
                    // No -Credential: Connect-SPOService triggers the
                    // standard modern-auth / EntraID sign-in pop-up (the
                    // same dialog shown from a regular PowerShell
                    // console).
                    break;
            }

            return command;
        }

        /// <summary>
        /// Skeleton: create the <c>Connect-MicrosoftTeams</c> command. The
        /// MicrosoftTeams module honors the same authentication shapes used
        /// by Connect-ExchangeOnline (UserPrincipalName for delegated auth;
        /// CertificateThumbprint + ApplicationId + TenantId for
        /// certificate-based app-only auth), so we reuse
        /// <see cref="AddAuthParameterForSession"/>. Extend this method when
        /// you need Teams-specific switches (e.g. <c>-TeamsEnvironmentName</c>).
        /// </summary>
        private PSCommand ConnectMicrosoftTeams(ConnectionSettings settings)
        {
            // Connect-MicrosoftTeams -Credential $credential
            // Connect-MicrosoftTeams -CertificateThumbprint "XXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXX" -ApplicationId "00000000-0000-0000-0000-000000000000" -TenantId "YYYYYYYY-YYYY-YYYY-YYYY-YYYYYYYYYYYY"
            // Connect-MicrosoftTeams -Certificate $cert -ApplicationId "00000000-0000-0000-0000-000000000000" -TenantId "YYYYYYYY-YYYY-YYYY-YYYY-YYYYYYYYYYYY"

            PSCommand command = new PSCommand();
            command.AddCommand("Connect-MicrosoftTeams");

            switch (settings.AuthMode)
            {
                case AuthenticationMode.SpecifiedCredentials:
                    // Create PSCredential from Username and Password and pass that to -Credential parameter.
                    if (!string.IsNullOrEmpty(settings.Username) && settings.Password != null)
                    {
                        PSCredential credential = BuildPSCredential(settings.Username, settings.Password);
                        command.AddParameter("Credential", credential);
                    }
                    break;

                case AuthenticationMode.Certificate:
                    if (settings.Certificate is null)
                    {
                        LogAutomation($"No certificate selected.{Environment.NewLine}");
                    }
                    else
                    {
                        command.AddParameter("Certificate", settings.Certificate);
                        command.AddParameter("ApplicationId", settings.AppID);
                        command.AddParameter("TenantId", settings.Organization);
                        LogAutomation($"Using certificate '{settings.Certificate.Thumbprint}' for Connect-MicrosoftTeams (ClientId '{settings.AppID}', TenantId '{settings.Organization}').{Environment.NewLine}");
                    }
                    break;

                default:
                    // No parameters: triggers modern auth interactive sign-in.
                    break;
            }

            return command;
        }

        /// <summary>
        /// Skeleton: create the <c>Connect-Entra</c> command from the
        /// Microsoft Entra PowerShell module. Mirrors
        /// <see cref="ConnectExchangeOnline"/>: delegated sign-in uses the
        /// signed-in / specified user; certificate-based app-only auth uses
        /// the thumbprint, AppId and tenant captured on the Configuration
        /// tab. Extend this method when you need Entra-specific switches
        /// (e.g. <c>-Scopes</c>).
        /// </summary>
        private PSCommand ConnectEntraID(ConnectionSettings settings)
        {
            PSCommand command = new PSCommand();
            command.AddCommand("Connect-AzureAD");
            //AddAuthParameterForSession(command, settings);
            return command;
        }

        /// <summary>
        /// Skeleton: create the <c>Connect-AipService</c> command from the
        /// AIPService module. The cmdlet accepts a
        /// <see cref="PSCredential"/> for delegated auth or a
        /// service-principal certificate; this skeleton wires up the same
        /// inputs used by the other connect commands via
        /// <see cref="AddAuthParameterForSession"/> and can be specialised
        /// later if your tenant requires AIP-specific parameters.
        /// </summary>
        private PSCommand ConnectAzureInformationProtection(ConnectionSettings settings)
        {
            PSCommand command = new PSCommand();
            command.AddCommand("Connect-AipService");
            //AddAuthParameterForSession(command, settings);
            return command;
        }

        /// <summary>
        /// Create local PowerShell session and import required modules
        /// This allows scripts and other cmdlets to be run as well as Exchange cmdlets
        /// </summary>
        internal Runspace? ConnectWithLocalPowerShell(ConnectionSettings settings)
        {
            Runspace? psRunspace = null;
            try
            {
                // The hosted PowerShell SDK inherits PSModulePath from the
                // current process. On Windows that default only contains the
                // Windows PowerShell module locations, so modules installed
                // for PowerShell 7 (e.g. PackageManagement under
                // 'C:\Program Files\PowerShell\Modules') are invisible and
                // ExchangeOnlineManagement fails to import with:
                //   "The required module 'PackageManagement' with version
                //    '1.4.4' is not loaded."
                // Mirror what pwsh.exe does at startup by prepending the
                // PowerShell 7 user/AllUsers/$PSHOME module folders.
                EnsurePowerShell7ModulePath();

                if (settings.UseOutOfProcessRunspace)
                {
                    // Out-of-process: spawn a child pwsh.exe and host the
                    // module-importing runspace inside it. The whole child
                    // process is discarded when the runspace is disposed,
                    // which is the workaround for the well-known
                    // ExchangeOnlineManagement memory leak.
                    //
                    // Uses the documented overload that takes an explicit
                    // PowerShellProcessInstance:
                    //   RunspaceFactory.CreateOutOfProcessRunspace(TypeTable, PowerShellProcessInstance)
                    // (see https://learn.microsoft.com/dotnet/api/system.management.automation.runspaces.runspacefactory.createoutofprocessrunspace)
                    // The default PowerShellProcessInstance points at the
                    // pwsh.exe that sits next to the SDK assemblies. In a
                    // hosted SDK app that path is
                    // 'bin\Debug\...\runtimes\win\lib\net10.0\pwsh.exe',
                    // which does not exist (only the managed DLLs ship
                    // there), and Open() fails with "The system cannot
                    // find the file specified". Resolve the installed
                    // PowerShell 7 launcher explicitly and override the
                    // child Process.StartInfo before opening the runspace.
                    //
                    // InitialSessionState / ApartmentState / ThreadOptions
                    // configured on this side do not apply across the
                    // process boundary; the child pwsh.exe owns its own
                    // session, threading and execution policy.
                    string? pwshPath = ResolvePwshExecutablePath();
                    if (string.IsNullOrEmpty(pwshPath))
                    {
                        LogAutomation($"Failed to create out-of-process runspace: could not locate pwsh.exe. Install PowerShell 7 or add it to PATH.{Environment.NewLine}");
                        return null;
                    }

                    PowerShellProcessInstance processInstance = new PowerShellProcessInstance();
                    System.Diagnostics.Process child = processInstance.Process;
                    child.StartInfo.FileName = pwshPath;
                    string? pwshDir = Path.GetDirectoryName(pwshPath);
                    if (!string.IsNullOrEmpty(pwshDir))
                    {
                        child.StartInfo.WorkingDirectory = pwshDir;
                    }

                    // Let the child pwsh.exe inherit this process's console
                    // window so MSAL/WAM running inside the child can find a
                    // parent HWND for its sign-in dialog. PowerShellProcessInstance
                    // defaults to CreateNoWindow=true, which prevents console
                    // inheritance and produces:
                    //   "A window handle must be configured.
                    //    See https://aka.ms/msal-net-wam".
                    // WindowStyle=Hidden keeps the inherited console invisible
                    // so it doesn't flash onto the screen. The console itself
                    // is allocated and parented to the main app window by
                    // EnsureBrokerParentWindow() below (called before any
                    // module-load cmdlets run).
                    child.StartInfo.CreateNoWindow = false;
                    child.StartInfo.WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden;

                    if (OperatingSystem.IsWindows())
                    {
                        EnsureBrokerParentWindow();
                    }

                    psRunspace = RunspaceFactory.CreateOutOfProcessRunspace(
                        typeTable: null,
                        processInstance: processInstance);
                    psRunspace.Open();
                    LogAutomation($"Created out-of-process runspace using '{pwshPath}'.{Environment.NewLine}");
                }
                else
                {
                    // Set the initial session state
                    InitialSessionState sessionState = InitialSessionState.CreateDefault();

                    // Allow signed/unsigned scripts to load inside this in-process
                    // runspace. This is scoped to the runspace only and does NOT
                    // alter the machine's PowerShell execution policy. Without this
                    // dependent modules such as PowerShellGet fail with:
                    //   "running scripts is disabled on this system".
                    sessionState.ExecutionPolicy = ExecutionPolicy.Bypass;

                    // Create the runspace
                    psRunspace = RunspaceFactory.CreateRunspace(sessionState);

                    // Connect-SPOService and Connect-ExchangeOnline drive their
                    // MSAL/ADAL interactive sign-in through an embedded WebView
                    // (and on Windows optionally WAM). Those UI hosts require the
                    // cmdlet pipeline to run on an STA thread. Without this the
                    // runspace inherits the apartment of the caller (a Task.Run
                    // MTA ThreadPool thread in this app), the auth UI never
                    // starts, no OAuth token is acquired, and Connect-SPOService
                    // fails inside IsTenantAdminSite with:
                    //   "No valid OAuth 2.0 authentication session exists".
                    // ThreadOptions.ReuseThread is required as well � with the
                    // default options the runspace runs the pipeline on the
                    // caller's thread and ignores ApartmentState entirely.
                    if (OperatingSystem.IsWindows())
                    {
                        psRunspace.ApartmentState = System.Threading.ApartmentState.STA;
                        psRunspace.ThreadOptions  = PSThreadOptions.ReuseThread;
                        LogAutomation("Set STA apartment state and ReuseThread options for interactive authentication UI support.");
                    }

                    psRunspace.Open();
                }

                // Explicitly import the required modules so any load failure
                // surfaces on the error stream instead of being hidden behind
                // implicit auto-loading when a cmdlet is first invoked.
                //   SharePoint Online: Microsoft.Online.SharePoint.PowerShell
                //   Exchange Online:   ExchangeOnlineManagement
                List<string> requiredModules = new List<string>();
                if (settings.LoadSharePointOnline) { requiredModules.Add("Microsoft.Online.SharePoint.PowerShell"); }
                if (settings.LoadExchangeOnline) { requiredModules.Add("ExchangeOnlineManagement"); }
                if (settings.LoadMicrosoftTeams) { requiredModules.Add("MicrosoftTeams"); }
                if (settings.LoadEntraID) { requiredModules.Add("Microsoft.Entra"); }
                if (settings.LoadAzureInformationProtection) { requiredModules.Add("AIPService"); }

                // Pre-load the PackageManagement / PowerShellGet dependency
                // chain. ExchangeOnlineManagement (and other modules) can
                // transitively trigger PowerShellGet, which declares
                // PackageManagement >= 1.4.4 in its RequiredModules. If we
                // don't preload PackageManagement first, that import fails
                // with: "The required module 'PackageManagement' with
                // version '1.4.4' is not loaded."
                if (requiredModules.Count > 0)
                {
                    PreloadDependencyModules(psRunspace);
                }

                if (requiredModules.Count > 0 && !ImportModules(psRunspace, requiredModules))
                {
                    // ImportModules already logged the underlying error.
                    psRunspace.Dispose();
                    return null;
                }

                if (settings.LoadExchangeOnline)
                {
                    // ExchangeOnlineManagement 3.x uses MSAL with the WAM
                    // (Web Account Manager) broker on Windows. WAM refuses
                    // to launch the sign-in UI without a parent window
                    // handle and fails with: "A window handle must be
                    // configured. See https://aka.ms/msal-net-wam".
                    // Avalonia/WinExe hosts don't have a console window, so
                    // ensure one exists before invoking Connect-ExchangeOnline.
                    // Device code flow does its own out-of-band auth and
                    // doesn't need a parent window, so the broker fix-up is
                    // unnecessary (and pointless on Linux/macOS).
                    //
                    // The same broker fix-up works for out-of-process
                    // runspaces because the child pwsh.exe is launched with
                    // CreateNoWindow=false and therefore inherits THIS
                    // process's console window (allocated below). MSAL
                    // inside the child resolves the parent HWND via
                    // GetConsoleWindow() and finds the same hidden console
                    // owned by the main app window.
                    if (!settings.ExchangeOnlineUseDeviceAuth)
                    {
                        EnsureBrokerParentWindow();
                    }

                    using PowerShell exoConnect = PowerShell.Create();
                    exoConnect.Runspace = psRunspace;
                    exoConnect.Commands = ConnectExchangeOnline(settings);
                    InvokeAndReport(exoConnect);

                    if (exoConnect.HadErrors
                        || exoConnect.InvocationStateInfo.State == PSInvocationState.Failed)
                    {
                        LogAutomation($"Connect-ExchangeOnline reported errors; aborting connection.{Environment.NewLine}");
                        psRunspace.Dispose();
                        return null;
                    }
                }

                if (settings.LoadSharePointOnline)
                {
                    PSCommand? spoCommand = ConnectSPOService(settings);
                    if (spoCommand is null)
                    {
                        // ConnectSPOService already logged the reason
                        // (missing URL / unsupported auth mode / etc.).
                        psRunspace.Dispose();
                        return null;
                    }

                    // Connect-SPOService surfaces the modern-auth /
                    // EntraID sign-in dialog (the same pop-up the user
                    // sees from a regular PowerShell console). MSAL needs
                    // a parent window handle for that dialog; in this
                    // hosted SDK runspace there is no console window, so
                    // ensure one exists (owned by the main app window)
                    // before invoking the cmdlet. Without this the
                    // cmdlet falls back to a console credential prompt
                    // and fails with: "A command that prompts the user
                    // failed because the host program ... does not
                    // support user interaction." Skipped for OOP because
                    // the broker fix-up would target this process's
                    // window, not the child runspace's host.
                    if (!settings.UseOutOfProcessRunspace)
                    {
                        EnsureBrokerParentWindow();
                    }

                    using PowerShell spoConnect = PowerShell.Create();
                    spoConnect.Runspace = psRunspace;
                    spoConnect.Commands = spoCommand;
                    InvokeAndReport(spoConnect);

                    if (spoConnect.HadErrors
                        || spoConnect.InvocationStateInfo.State == PSInvocationState.Failed)
                    {
                        LogAutomation($"Connect-SPOService reported errors; aborting connection.{Environment.NewLine}");
                        psRunspace.Dispose();
                        return null;
                    }
                }

                if (settings.LoadMicrosoftTeams)
                {
                    using PowerShell teamsConnect = PowerShell.Create();
                    teamsConnect.Runspace = psRunspace;
                    teamsConnect.Commands = ConnectMicrosoftTeams(settings);
                    InvokeAndReport(teamsConnect);

                    if (teamsConnect.HadErrors
                        || teamsConnect.InvocationStateInfo.State == PSInvocationState.Failed)
                    {
                        LogAutomation($"Connect-MicrosoftTeams reported errors; aborting connection.{Environment.NewLine}");
                        psRunspace.Dispose();
                        return null;
                    }
                }

                if (settings.LoadEntraID)
                {
                    using PowerShell entraConnect = PowerShell.Create();
                    entraConnect.Runspace = psRunspace;
                    entraConnect.Commands = ConnectEntraID(settings);
                    InvokeAndReport(entraConnect);

                    if (entraConnect.HadErrors
                        || entraConnect.InvocationStateInfo.State == PSInvocationState.Failed)
                    {
                        LogAutomation($"Connect-Entra reported errors; aborting connection.{Environment.NewLine}");
                        psRunspace.Dispose();
                        return null;
                    }
                }

                if (settings.LoadAzureInformationProtection)
                {
                    using PowerShell aipConnect = PowerShell.Create();
                    aipConnect.Runspace = psRunspace;
                    aipConnect.Commands = ConnectAzureInformationProtection(settings);
                    InvokeAndReport(aipConnect);

                    if (aipConnect.HadErrors
                        || aipConnect.InvocationStateInfo.State == PSInvocationState.Failed)
                    {
                        LogAutomation($"Connect-AipService reported errors; aborting connection.{Environment.NewLine}");
                        psRunspace.Dispose();
                        return null;
                    }
                }

                return psRunspace;
            }
            catch (Exception ex)
            {
                LogAutomation($"Failed to connect runspace: {ex.Message}{Environment.NewLine}");
                psRunspace?.Dispose();
                return null;
            }
        }

        /// <summary>
        /// Import the given modules in the supplied runspace and surface any
        /// load errors via <see cref="LogError"/>. Returns <c>true</c> when
        /// every module reports loaded, otherwise <c>false</c>.
        /// </summary>
        private bool ImportModules(Runspace runspace, IEnumerable<string> moduleNames)
        {
            using PowerShell ps = PowerShell.Create();
            ps.Runspace = runspace;
            ps.AddCommand("Import-Module")
              .AddParameter("Name", moduleNames.ToArray())
              .AddParameter("ErrorAction", "Stop")
              .AddParameter("PassThru", true);

            try
            {
                Collection<PSObject> loaded = ps.Invoke();

                foreach (VerboseRecord v in ps.Streams.Verbose)
                {
                    LogVerbose($"{v.Message}{Environment.NewLine}");
                }

                if (ps.HadErrors)
                {
                    foreach (ErrorRecord err in ps.Streams.Error)
                    {
                        // Walk inner exceptions so the actual cause (execution
                        // policy, missing dependency, signature, etc.) is shown.
                        LogError(FormatErrorRecord(err));
                        LogDependencyHintIfApplicable(err);
                    }
                    return false;
                }

                foreach (PSObject mod in loaded)
                {
                    LogAutomation($"Loaded module: {mod}{Environment.NewLine}");
                }
                return true;
            }
            catch (Exception ex)
            {
                LogAutomation($"Failed to import module(s) [{string.Join(", ", moduleNames)}]: {ex.Message}{Environment.NewLine}");
                LogDependencyHintIfApplicable(ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Ensure the host process exposes a window handle that MSAL's WAM
        /// broker can use as the parent for the interactive sign-in dialog.
        /// In console hosts <c>GetConsoleWindow()</c> returns a valid HWND
        /// automatically; in GUI hosts (Avalonia/WinForms/WPF launched as
        /// <c>WinExe</c>) there is no console, so MSAL throws
        /// "A window handle must be configured" before any UI is shown.
        /// <para/>
        /// On Windows we allocate a console for the process (idempotent —
        /// only allocated once and only if one isn't already attached) so
        /// the broker has an anchor HWND. No-op on non-Windows platforms,
        /// where WAM is not used.
        /// </summary>
        private void EnsureBrokerParentWindow()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                IntPtr hWnd = NativeMethods.GetConsoleWindow();
                if (hWnd == IntPtr.Zero)
                {
                    if (!NativeMethods.AllocConsole())
                    {
                        LogAutomation($"AllocConsole failed (error {Marshal.GetLastWin32Error()}); MSAL/WAM may still fail.{Environment.NewLine}");
                        return;
                    }

                    hWnd = NativeMethods.GetConsoleWindow();
                    if (hWnd == IntPtr.Zero)
                    {
                        return;
                    }

                    // The console is only needed as an HWND anchor for the
                    // broker dialog — hide it so it doesn't clutter the UI.
                    NativeMethods.ShowWindow(hWnd, NativeMethods.SW_HIDE);
                    LogAutomation($"Allocated hidden console window for MSAL/WAM broker parenting.{Environment.NewLine}");
                }

                // Make the (hidden) console an owned window of the host
                // application's main window so that any MSAL/WAM dialog
                // parented to the console inherits its Z-order group from
                // the main window. Without this the sign-in dialog can be
                // pushed behind the main window on a reconnect because the
                // hidden console isn't in the foreground Z-order group.
                // Re-applied on every call because the OS clears the owner
                // relationship in some edge cases (e.g. after the dialog
                // closes).
                IntPtr owner = OwnerWindowHandle;
                if (owner != IntPtr.Zero)
                {
                    _ = NativeMethods.SetWindowLongPtr(
                        hWnd,
                        NativeMethods.GWLP_HWNDPARENT,
                        owner);
                }
            }
            catch (Exception ex)
            {
                LogAutomation($"Could not prepare broker parent window: {ex.Message}{Environment.NewLine}");
            }
        }

        [SupportedOSPlatform("windows")]
        private static class NativeMethods
        {
            internal const int SW_HIDE = 0;
            internal const int GWLP_HWNDPARENT = -8;

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool AllocConsole();

            [DllImport("kernel32.dll")]
            internal static extern IntPtr GetConsoleWindow();

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

            // SetWindowLongPtrW is the correct entry point for 64-bit
            // processes; the W variant works on both 32 and 64-bit Windows
            // when used via P/Invoke.
            [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
            internal static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
        }

        /// <summary>
        /// Prepend the standard PowerShell 7 module folders to the current
        /// process' <c>PSModulePath</c> so a hosted runspace can discover
        /// modules installed for pwsh.exe (e.g. PackageManagement,
        /// PowerShellGet, ExchangeOnlineManagement). Without this the
        /// runspace inherits only the Windows PowerShell module locations
        /// and transitive dependencies such as PackageManagement 1.4.4 fail
        /// to load.
        /// </summary>
        private void EnsurePowerShell7ModulePath()
        {
            List<string> candidatePaths = new List<string>();

            // CurrentUser scope (honors OneDrive Known Folder redirection
            // because GetFolderPath returns the redirected Documents path).
            string userDocuments = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrEmpty(userDocuments))
            {
                candidatePaths.Add(Path.Combine(userDocuments, "PowerShell", "Modules"));
            }

            // AllUsers scope for PowerShell 7.
            string programFiles = Environment.GetEnvironmentVariable("ProgramFiles")
                ?? @"C:\Program Files";
            candidatePaths.Add(Path.Combine(programFiles, "PowerShell", "Modules"));

            // $PSHOME\Modules for the installed PowerShell 7. We don't know
            // the exact major version that's installed, so probe the common
            // ones in newest-first order.
            foreach (string version in new[] { "7", "7-preview" })
            {
                candidatePaths.Add(Path.Combine(programFiles, "PowerShell", version, "Modules"));
            }

            string existing = Environment.GetEnvironmentVariable("PSModulePath") ?? string.Empty;
            HashSet<string> existingSet = new HashSet<string>(
                existing.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries),
                StringComparer.OrdinalIgnoreCase);

            List<string> toPrepend = new List<string>();
            foreach (string path in candidatePaths)
            {
                if (string.IsNullOrEmpty(path) || existingSet.Contains(path))
                {
                    continue;
                }

                // Only add real folders so we don't pollute the path with
                // entries that will never resolve.
                if (Directory.Exists(path))
                {
                    toPrepend.Add(path);
                    existingSet.Add(path);
                }
            }

            if (toPrepend.Count == 0)
            {
                return;
            }

            string updated = string.Join(Path.PathSeparator.ToString(), toPrepend);
            if (!string.IsNullOrEmpty(existing))
            {
                updated = updated + Path.PathSeparator + existing;
            }

            Environment.SetEnvironmentVariable("PSModulePath", updated);
            LogAutomation($"PSModulePath augmented with: {string.Join(", ", toPrepend)}{Environment.NewLine}");
        }

        /// <summary>
        /// Locate an installed PowerShell 7 <c>pwsh.exe</c> for use as the
        /// host of an out-of-process runspace. The default
        /// <see cref="PowerShellProcessInstance"/> launcher resolution looks
        /// next to the <c>Microsoft.PowerShell.SDK</c> assemblies, which in
        /// a hosted SDK app is <c>bin\Debug\...\runtimes\win\lib\net10.0\</c>
        /// (DLLs only, no executable). Probes (in order):
        ///   1. <c>POWERSHELL_7_HOME</c> / <c>PSHOME</c> environment variables.
        ///   2. Standard AllUsers installs under
        ///      <c>%ProgramFiles%\PowerShell\7</c> and <c>7-preview</c>.
        ///   3. <c>pwsh.exe</c> resolved through <c>PATH</c>.
        /// Returns <c>null</c> if no executable can be found.
        /// </summary>
        private static string? ResolvePwshExecutablePath()
        {
            foreach (string envName in new[] { "POWERSHELL_7_HOME", "PSHOME" })
            {
                string? home = Environment.GetEnvironmentVariable(envName);
                if (!string.IsNullOrEmpty(home))
                {
                    string candidate = Path.Combine(home, "pwsh.exe");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }

            string programFiles = Environment.GetEnvironmentVariable("ProgramFiles")
                ?? @"C:\Program Files";
            foreach (string version in new[] { "7", "7-preview" })
            {
                string candidate = Path.Combine(programFiles, "PowerShell", version, "pwsh.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            string? pathVar = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathVar))
            {
                foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        string candidate = Path.Combine(dir.Trim(), "pwsh.exe");
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                    catch
                    {
                        // Ignore malformed PATH entries.
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Best-effort import of modules that are commonly pulled in
        /// transitively by Exchange Online / SharePoint Online module load
        /// chains. Failures are logged as verbose only; the caller can still
        /// proceed and the real failure (if any) surfaces during the
        /// subsequent <see cref="ImportModules"/> call.
        /// </summary>
        private void PreloadDependencyModules(Runspace runspace)
        {
            string[] dependencies = { "PackageManagement", "PowerShellGet" };

            foreach (string name in dependencies)
            {
                using PowerShell ps = PowerShell.Create();
                ps.Runspace = runspace;
                ps.AddCommand("Import-Module")
                  .AddParameter("Name", name)
                  .AddParameter("ErrorAction", "SilentlyContinue")
                  .AddParameter("PassThru", true);

                try
                {
                    Collection<PSObject> loaded = ps.Invoke();
                    foreach (PSObject mod in loaded)
                    {
                        LogAutomation($"Preloaded dependency: {mod}{Environment.NewLine}");
                    }
                }
                catch (Exception ex)
                {
                    LogAutomation($"Preload of '{name}' skipped: {ex.Message}{Environment.NewLine}");
                }
            }
        }

        /// <summary>
        /// Detects "required module 'X' with version 'Y' is not loaded" failure and appends an install hint.
        /// </summary>
        private void LogDependencyHintIfApplicable(ErrorRecord record)
            => LogDependencyHintIfApplicable(record.Exception?.Message ?? record.ToString());

        private void LogDependencyHintIfApplicable(string? message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return;
            }

            if (message.Contains("PackageManagement", StringComparison.OrdinalIgnoreCase) &&
                message.Contains("not loaded", StringComparison.OrdinalIgnoreCase))
            {
                LogAutomation(
                    "Hint: install or update PackageManagement from an elevated PowerShell prompt:" + Environment.NewLine +
                    "  Install-Module PackageManagement -Force -AllowClobber -Scope CurrentUser" + Environment.NewLine +
                    "If you also see this for PowerShellGet, run:" + Environment.NewLine +
                    "  Install-Module PowerShellGet      -Force -AllowClobber -Scope CurrentUser" + Environment.NewLine);
            }
        }

        private static string FormatErrorRecord(ErrorRecord record)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(record.ToString());

            Exception? ex = record.Exception;
            while (ex?.InnerException is not null)
            {
                ex = ex.InnerException;
                sb.Append(Environment.NewLine);
                sb.Append("  -> ");
                sb.Append(ex.Message);
            }

            if (!string.IsNullOrEmpty(record.ScriptStackTrace))
            {
                sb.Append(Environment.NewLine);
                sb.Append(record.ScriptStackTrace);
            }

            sb.Append(Environment.NewLine);
            return sb.ToString();
        }

        /// <summary>
        /// Render a property value in a UI-friendly form. PowerShell objects
        /// often surface multi-valued properties as <see cref="System.Collections.ArrayList"/>
        /// (or other <see cref="System.Collections.IEnumerable"/> instances)
        /// whose default <c>ToString()</c> just returns the type name.
        /// Expand those into PowerShell's familiar <c>{a, b, c}</c> form and
        /// unwrap <see cref="PSObject"/> instances so we display the inner
        /// value rather than the wrapper type.
        /// </summary>
        private static string FormatPropertyValue(object? value)
        {
            if (value is null)
            {
                return string.Empty;
            }

            // PSObject.BaseObject is the actual CLR value; unwrap so the
            // checks below see ArrayList/string/etc. rather than PSObject.
            if (value is PSObject ps)
            {
                if (ps.BaseObject is null || ReferenceEquals(ps.BaseObject, ps))
                {
                    return ps.ToString();
                }

                return FormatPropertyValue(ps.BaseObject);
            }

            // Strings are IEnumerable<char> — keep them as-is.
            if (value is string s)
            {
                return s;
            }

            if (value is System.Collections.IEnumerable enumerable)
            {
                List<string> items = new List<string>();
                foreach (object? item in enumerable)
                {
                    items.Add(FormatPropertyValue(item));
                }

                return "{" + string.Join(", ", items) + "}";
            }

            return value.ToString() ?? string.Empty;
        }

        private static PSCredential BuildPSCredential(string username, string? password)
        {
            SecureString securePassword = new SecureString();
            if (!string.IsNullOrEmpty(password))
            {
                foreach (char c in password)
                {
                    securePassword.AppendChar(c);
                }
            }
            securePassword.MakeReadOnly();
            return new PSCredential(username, securePassword);
        }

        /// <summary>
        /// <see cref="TextWriter"/> that forwards everything written to it to a
        /// caller-supplied callback. Used to redirect <see cref="Console.Out"/>
        /// (and <see cref="Console.Error"/>) into the UI log sinks while a
        /// PowerShell pipeline is running, so that text produced by code paths
        /// that bypass PowerShell's streams — most importantly the MSAL device
        /// code callback used by Connect-ExchangeOnline -Device, which writes
        /// the sign-in URL and user code directly to System.Console — is
        /// surfaced to the user instead of being silently dropped.
        /// </summary>
        private sealed class ActionTextWriter : TextWriter
        {
            private readonly Action<string>? _sink;
            private readonly StringBuilder _buffer = new StringBuilder();
            private readonly object _lock = new object();

            public ActionTextWriter(Action<string>? sink)
            {
                _sink = sink;
            }

            public override Encoding Encoding => Encoding.UTF8;

            public override void Write(char value)
            {
                lock (_lock)
                {
                    _buffer.Append(value);
                    if (value == '\n')
                    {
                        FlushBufferUnlocked();
                    }
                }
            }

            public override void Write(string? value)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return;
                }

                lock (_lock)
                {
                    _buffer.Append(value);
                    if (value!.IndexOf('\n') >= 0)
                    {
                        FlushBufferUnlocked();
                    }
                }
            }

            public override void WriteLine(string? value)
            {
                lock (_lock)
                {
                    _buffer.Append(value);
                    _buffer.Append(Environment.NewLine);
                    FlushBufferUnlocked();
                }
            }

            public override void WriteLine()
            {
                lock (_lock)
                {
                    _buffer.Append(Environment.NewLine);
                    FlushBufferUnlocked();
                }
            }

            public override void Flush()
            {
                lock (_lock)
                {
                    FlushBufferUnlocked();
                }
            }

            private void FlushBufferUnlocked()
            {
                if (_buffer.Length == 0)
                {
                    return;
                }

                string pending = _buffer.ToString();
                _buffer.Clear();
                try { _sink?.Invoke(pending); }
                catch { /* never let a UI sink failure crash the runspace */ }
            }
        }
    }
}
