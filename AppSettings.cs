namespace PowerShell_Automation_Sample
{
    /// <summary>
    /// Snapshot of the Configuration tab and Script Editor that is
    /// persisted to disk by <see cref="SettingsManager"/> when the user
    /// opts in via the "Remember settings" checkbox. The on-disk file is
    /// encrypted with Windows DPAPI (CurrentUser scope) so all fields �
    /// including the password fields � are protected at rest, but only
    /// against other users on the same machine.
    /// </summary>
    public class AppSettings
    {
        /// <summary>
        /// Master opt-in. When <c>false</c>, no settings file is written
        /// (and an existing one is removed when the user clears the
        /// checkbox). Persisted so the checkbox stays checked across
        /// launches once the user has opted in.
        /// </summary>
        public bool RememberSettings { get; set; }

        // Connect Runspaces
        public bool UsePowerShellUrl { get; set; }
        public string? PowerShellUrl { get; set; }
        public string? ConfigurationName { get; set; }

        public bool LoadExchangeOnline { get; set; } = true;
        public bool ExchangeOnlineUseDeviceAuth { get; set; }

        public bool LoadSharePointOnline { get; set; }
        public string? SharePointOnlineUrl { get; set; }

        public bool LoadMicrosoftTeams { get; set; }
        public bool LoadEntraID { get; set; }
        public bool LoadAzureInformationProtection { get; set; }

        // When true, the module-hosting runspace is created out-of-process
        // via RunspaceFactory.CreateOutOfProcessRunspace so a child pwsh.exe
        // hosts the modules. Mitigates the ExchangeOnlineManagement module's
        // known memory leak by discarding the child on disconnect.
        public bool UseOutOfProcessRunspace { get; set; }

        // Authentication. Stored as a string so the file format is
        // self-describing and robust against future enum reordering.
        // Expected values: "LoggedOnUser", "SpecifiedCredentials",
        // "Certificate". Defaults match the XAML's IsChecked defaults.
        public string AuthMode { get; set; } = "SpecifiedCredentials";

        public string? Username { get; set; }
        public string? Password { get; set; }

        // Certificate source: "Store" or "File".
        public string CertSource { get; set; } = "Store";

        /// <summary>
        /// Thumbprint of the certificate that was selected from
        /// <c>CurrentUser\My</c>. Re-resolved against the live store at
        /// load time; if the certificate is no longer present the
        /// selection is silently left empty.
        /// </summary>
        public string? CertStoreThumbprint { get; set; }

        public string? CertFilePath { get; set; }
        public string? CertFilePassword { get; set; }

        // Common certificate-auth parameters.
        public string? AppId { get; set; }
        public string? Organization { get; set; }

        // Script Editor contents.
        public string? ScriptText { get; set; }
    }
}
