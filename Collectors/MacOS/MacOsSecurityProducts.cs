namespace AssetBeeDrone.Collectors.MacOS;

/// <summary>
/// Third-party antivirus / EDR detection for macOS. Endpoint Security system extensions
/// (<c>systemextensionsctl list</c>) find products even outside the catalog and say whether they
/// are enabled. Not every product ships one (F-Secure does not), so catalog products are also
/// matched by installer receipt, launchd job label, and app/folder name in the usual install
/// locations, which survives vendors renaming their apps between versions.
/// </summary>
internal static class MacOsSecurityProducts
{
    /// <param name="Name">Name reported in inventory.</param>
    /// <param name="BundleIdPrefixes">Reverse-DNS prefixes for packages, launchd labels and extensions.</param>
    /// <param name="Keywords">Whole-word matches against entries in <see cref="KeywordSearchRoots"/>.</param>
    /// <param name="Paths">Exact paths for installs whose names do not contain the brand.</param>
    /// <param name="ExtensionOnly">
    /// Only an active Endpoint Security extension counts, because the vendor's other packages
    /// (e.g. an MDM agent) are present whether or not the protection feature is turned on.
    /// </param>
    internal sealed record Product(
        string Name,
        string[] BundleIdPrefixes,
        string[] Keywords,
        string[]? Paths = null,
        bool ExtensionOnly = false);

    internal sealed record EndpointSecurityExtension(
        string BundleId,
        string? Version,
        string DisplayName,
        bool Enabled);

    internal static readonly string[] KeywordSearchRoots =
    [
        "/Applications",
        "/Library/Application Support",
        "/Library",
    ];

    internal static readonly Product[] Catalog =
    [
        // Enterprise endpoint protection / EDR
        new("Microsoft Defender for Endpoint", ["com.microsoft.wdav"], ["Microsoft Defender"]),
        new("CrowdStrike Falcon", ["com.crowdstrike"], ["CrowdStrike"],
            ["/Applications/Falcon.app", "/Library/CS"]),
        new("SentinelOne", ["com.sentinelone"], ["SentinelOne"], ["/Library/Sentinel"]),
        new("Sophos", ["com.sophos"], ["Sophos", "Intercept X"]),
        new("Trellix / McAfee", ["com.mcafee", "com.trellix", "com.fireeye"],
            ["McAfee", "Trellix", "FireEye"], ["/usr/local/McAfee"]),
        new("Symantec Endpoint Protection", ["com.symantec", "com.broadcom.symantec"], ["Symantec"]),
        new("Carbon Black", ["com.vmware.carbonblack", "com.carbonblack", "com.broadcom.carbonblack", "com.confer"],
            ["Carbon Black", "CarbonBlack"], ["/Applications/Confer.app"]),
        new("Cortex XDR", ["com.paloaltonetworks"], ["Cortex XDR", "Traps", "PaloAltoNetworks"]),
        new("Cisco Secure Endpoint", ["com.cisco.amp", "com.cisco.secureendpoint", "com.sourcefire"],
            ["Cisco Secure Endpoint", "Cisco AMP"], ["/opt/cisco/amp"]),
        new("Trend Micro", ["com.trendmicro"],
            ["Trend Micro", "TrendMicro", "Antivirus One", "Worry-Free", "Apex One"]),
        new("ESET", ["com.eset"], ["ESET"]),
        new("Bitdefender", ["com.bitdefender"], ["Bitdefender", "GravityZone"],
            ["/Applications/Endpoint Security for Mac.app"]),
        new("Kaspersky", ["com.kaspersky"], ["Kaspersky"]),
        // Covers Panda Dome, Endpoint Protection (Plus), Adaptive Defense (360) and WatchGuard
        // EPP / EDR / EPDR / Advanced EPDR, DNSWatchGO and the WatchGuard Agent.
        new("WatchGuard / Panda Security", ["com.pandasecurity", "com.watchguard"],
            ["Panda", "WatchGuard", "DNSWatchGO", "Adaptive Defense"]),
        new("F-Secure", ["com.f-secure", "com.fsecure"], ["F-Secure"]),
        new("WithSecure", ["com.withsecure"], ["WithSecure"]),
        new("Jamf Protect", ["com.jamf.protect"], ["Jamf Protect", "JamfProtect"]),
        new("Huntress", ["com.huntress"], ["Huntress"]),
        new("Cylance", ["com.cylance", "com.blackberry.cylance"], ["Cylance", "CylancePROTECT"]),
        new("Elastic Defend", ["co.elastic.endpoint", "co.elastic"], ["Elastic Endpoint"],
            ["/Library/Elastic/Endpoint"]),
        new("Check Point Harmony Endpoint", ["com.checkpoint"], ["Check Point", "Checkpoint", "Harmony Endpoint"]),
        new("Fortinet FortiClient / FortiEDR", ["com.fortinet"], ["FortiClient", "FortiEDR"]),
        new("Cybereason", ["com.cybereason"], ["Cybereason"]),
        new("Arctic Wolf", ["com.arcticwolf", "com.arcticwolfnetworks"], ["Arctic Wolf", "ArcticWolf"]),
        new("Deep Instinct", ["com.deepinstinct"], ["Deep Instinct", "DeepInstinct"]),
        new("Secureworks Taegis", ["com.secureworks"], ["Taegis", "Secureworks"]),
        new("Uptycs", ["com.uptycs"], ["Uptycs"]),
        new("Wazuh", ["com.wazuh"], ["Wazuh"], ["/Library/Ossec"]),
        new("ThreatLocker", ["com.threatlocker"], ["ThreatLocker"]),
        new("Heimdal", ["com.heimdalsecurity", "com.heimdal"], ["Heimdal"]),
        new("Acronis Cyber Protect", ["com.acronis.cyberprotect"], ["Acronis Cyber Protect"]),
        new("Field Effect Covalence", ["com.fieldeffect"], ["Covalence", "Field Effect"]),
        new("VIPRE", ["com.vipre", "com.threattrack"], ["VIPRE"]),
        new("Seqrite / Quick Heal", ["com.seqrite", "com.quickheal"], ["Seqrite", "Quick Heal"]),
        new("Comodo / Xcitium", ["com.comodo", "com.xcitium"], ["Comodo", "Xcitium"]),
        new("Kandji EDR", ["io.kandji"], [], ExtensionOnly: true),

        // Home antivirus and security suites
        new("Norton", ["com.norton", "com.nortonlifelock", "com.gendigital.norton"], ["Norton"]),
        new("BullGuard", ["com.bullguard"], ["BullGuard"]),
        new("Malwarebytes / ThreatDown", ["com.malwarebytes", "com.threatdown"], ["Malwarebytes", "ThreatDown"]),
        new("Avast", ["com.avast"], ["Avast"]),
        new("AVG AntiVirus", ["com.avg"], ["AVG"]),
        new("Avira", ["com.avira"], ["Avira"]),
        new("Intego", ["com.intego"], ["Intego", "VirusBarrier"]),
        new("Webroot / OpenText Endpoint Protection", ["com.webroot", "com.opentext"], ["Webroot", "OpenText"]),
        new("G DATA", ["de.gdata", "com.gdata"], ["G DATA", "GDATA"]),
        new("Dr.Web", ["com.drweb", "ru.drweb"], ["Dr.Web", "DrWeb"]),
        new("TotalAV", ["com.totalav", "net.protected"], ["TotalAV", "Total AV"]),
        new("Aura Antivirus", ["com.aura.antivirus", "com.aura.security"], ["Aura Antivirus", "Aura Security"]),
        new("Surfshark Antivirus", ["com.surfshark.antivirus"], ["Surfshark Antivirus"]),
        new("MacKeeper", ["com.mackeeper", "com.kromtech"], ["MacKeeper"]),
        new("Moonlock", ["com.macpaw.moonlock"], ["Moonlock"]),
        new("CleanMyMac", ["com.macpaw.CleanMyMac", "com.macpaw.CleanMyMac4", "com.macpaw.CleanMyMac5"],
            ["CleanMyMac"]),
        new("MacScan", ["com.securemac"], ["MacScan", "SecureMac"]),

        // Free and open-source scanners and tools
        new("ClamXAV", ["uk.co.canimaansoftware"], ["ClamXAV"]),
        new("ClamAV", ["net.clamav", "homebrew.mxcl.clamav"], ["ClamAV"],
            ["/opt/homebrew/bin/clamscan", "/usr/local/bin/clamscan", "/usr/local/clamav/bin/clamscan"]),
        new("DetectX Swift", ["com.sqwarq"], ["DetectX"]),
        new("Objective-See BlockBlock", ["com.objective-see.blockblock"], ["BlockBlock"]),
        new("Objective-See KnockKnock", ["com.objective-see.knockknock"], ["KnockKnock"]),
        new("Objective-See LuLu", ["com.objective-see.lulu"], ["LuLu"]),
        new("Objective-See OverSight", ["com.objective-see.oversight"], ["OverSight"]),
    ];

    /// <summary>
    /// Apple's built-in malware tools besides XProtect / Gatekeeper. MRT was replaced by
    /// XProtect Remediator (XProtect.app) in macOS 12.3+, so either may be present.
    /// </summary>
    internal static readonly (string Name, string Path)[] AppleMalwareRemovalTools =
    [
        ("Apple XProtect Remediator", "/Library/Apple/System/Library/CoreServices/XProtect.app"),
        ("Apple Malware Removal Tool (MRT)", "/Library/Apple/System/Library/CoreServices/MRT.app"),
        ("Apple Malware Removal Tool (MRT)", "/System/Library/CoreServices/MRT.app"),
    ];

    private const string EndpointSecurityCategory = "com.apple.system_extension.endpoint_security";

    /// <summary>
    /// Parses <c>systemextensionsctl list</c>. Rows are tab-separated:
    /// enabled, active, teamID, "bundleID (version)", name, "[state]", grouped under
    /// "--- category" headers. Extensions waiting to be removed are skipped.
    /// </summary>
    internal static IReadOnlyList<EndpointSecurityExtension> ParseEndpointSecurityExtensions(string output)
    {
        List<EndpointSecurityExtension> extensions = [];
        bool inEndpointSecurity = false;
        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (line.StartsWith("---", StringComparison.Ordinal))
            {
                inEndpointSecurity = line.Contains(EndpointSecurityCategory, StringComparison.Ordinal);
                continue;
            }

            if (!inEndpointSecurity)
            {
                continue;
            }

            string[] columns = line.Split('\t');
            if (columns.Length < 6 || !columns[^1].StartsWith('['))
            {
                continue;
            }

            string state = columns[^1];
            if (!state.Contains("activated", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string idAndVersion = columns[3].Trim();
            int paren = idAndVersion.IndexOf(" (", StringComparison.Ordinal);
            string bundleId = paren > 0 ? idAndVersion[..paren] : idAndVersion;
            string? version = paren > 0
                ? idAndVersion[(paren + 2)..].TrimEnd(')').Split('/')[0]
                : null;

            extensions.Add(new EndpointSecurityExtension(
                bundleId,
                string.IsNullOrWhiteSpace(version) ? null : version,
                columns[4].Trim(),
                state.Contains("activated enabled", StringComparison.OrdinalIgnoreCase)));
        }

        return extensions;
    }

    /// <summary>
    /// Parses <c>launchctl list</c> ("PID\tStatus\tLabel"); a numeric PID means the job is running.
    /// </summary>
    internal static IReadOnlyList<(string Label, bool Running)> ParseLaunchctlList(string output)
    {
        List<(string Label, bool Running)> jobs = [];
        foreach (string rawLine in output.Split('\n'))
        {
            string[] columns = rawLine.TrimEnd('\r').Split('\t');
            if (columns.Length < 3 || columns[0] == "PID")
            {
                continue;
            }

            jobs.Add((columns[2].Trim(), int.TryParse(columns[0], out _)));
        }

        return jobs;
    }

    /// <summary>
    /// Matches a package ID, launchd label or extension bundle ID by vendor prefix.
    /// <paramref name="isExtension"/> admits <see cref="Product.ExtensionOnly"/> products.
    /// </summary>
    internal static Product? MatchBundleId(string bundleId, bool isExtension = false) =>
        Catalog.FirstOrDefault(product =>
            (isExtension || !product.ExtensionOnly) &&
            product.BundleIdPrefixes.Any(prefix =>
                bundleId.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                bundleId.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Matches a folder or app name (e.g. "ESET Endpoint Security.app") against the catalog. A
    /// keyword must appear as whole words, so "ESET" does not match "Reset Tool.app".
    /// </summary>
    internal static Product? MatchName(string entryName)
    {
        string name = entryName.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            ? entryName[..^4]
            : entryName;
        return Catalog.FirstOrDefault(product => product.Keywords.Any(keyword => ContainsWord(name, keyword)));
    }

    private static bool ContainsWord(string text, string word)
    {
        int index = 0;
        while ((index = text.IndexOf(word, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = index + word.Length;
            bool startsAtBoundary = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            bool endsAtBoundary = end == text.Length || !char.IsLetterOrDigit(text[end]);
            if (startsAtBoundary && endsAtBoundary)
            {
                return true;
            }

            index = end;
        }

        return false;
    }

    // Apple's own Endpoint Security clients are covered by the XProtect / Gatekeeper entries.
    internal static bool IsApple(string bundleId) =>
        bundleId.StartsWith("com.apple.", StringComparison.OrdinalIgnoreCase);
}
