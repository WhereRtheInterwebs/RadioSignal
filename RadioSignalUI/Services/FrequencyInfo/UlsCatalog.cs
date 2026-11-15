namespace RadioSignalUI.Services.FrequencyInfo;

/// <summary>
/// The FCC ULS weekly licence files worth having for a receiver, and the names of the radio services in them.
/// Each is a zip of pipe-delimited record files (HD header, EN entity, LO location, FR frequency, EM emission), at
/// https://data.fcc.gov/download/pub/uls/complete/l_{code}.zip, rebuilt by the FCC every weekend.
/// </summary>
public static class UlsCatalog
{
    public sealed record File(string Code, string Name, string Covers, int ApproxMB)
    {
        public string Url => $"https://data.fcc.gov/download/pub/uls/complete/l_{Code}.zip";
    }

    public static IReadOnlyList<File> Files { get; } =
    [
        new("coast", "Marine coast & aviation ground", "Marine coast stations, UNICOM/FBO and aeronautical fixed sites", 10),
        new("paging", "Paging", "Paging transmitters (152–159, 454–460, 929–932 MHz)", 7),
        new("LMbcast", "Broadcast auxiliary", "Remote pickup and studio links used by broadcasters", 8),
        new("gmrs", "GMRS", "GMRS licences (most have no fixed site; repeaters may)", 55),
        new("LMcomm", "Commercial land mobile", "SMR, 220 MHz, 800/900 MHz trunked and other commercial mobile", 82),
        new("LMpriv", "Private land mobile", "Business, public safety, utilities, railroads: most two-way radio", 426),
        new("micro", "Microwave", "Point-to-point microwave links (mostly above the HackRF's best range)", 209),
    ];

    public static File? Find(string code) => Files.FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase));

    /// <summary>Readable name for a ULS radio service code (HD record), or the code itself.</summary>
    public static string RadioServiceName(string code) => code switch
    {
        "AA" => "Aviation auxiliary group",
        "AF" => "Aeronautical fixed",
        "AR" => "Aeronautical advisory (UNICOM)",
        "MA" => "Marine auxiliary",
        "MC" => "Marine coast (VHF)",
        "MK" => "Alaska group, private fixed",
        "MR" => "Marine radiolocation",
        "IG" => "Industrial/business",
        "PW" => "Public safety",
        "RP" => "Broadcast remote pickup",
        "ZA" => "GMRS",
        "CD" => "Paging and radiotelephone",
        "CP" => "Paging",
        "CF" => "Common carrier fixed microwave",
        "MG" => "Private microwave",
        _ => code,
    };

    /// <summary>Readable name for a station class code (FR record): base, repeater, mobile…</summary>
    public static string StationClassName(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return "";
        code = code.Trim().ToUpperInvariant();
        return code switch
        {
            _ when code.StartsWith("FB2") => "repeater",
            _ when code.StartsWith("FB4") => "community repeater",
            _ when code.StartsWith("FB") => "base",
            _ when code.StartsWith("FX") => "fixed/control",
            _ when code.StartsWith("MO") => "mobile",
            _ when code.StartsWith("FC") => "coast",
            _ when code.StartsWith("FA") => "aeronautical ground",
            _ when code.StartsWith("ML") => "mobile (land)",
            _ => code,
        };
    }
}
