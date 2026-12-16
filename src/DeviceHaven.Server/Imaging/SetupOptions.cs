namespace DeviceHaven.Server.Imaging;

/// <summary>A choice in a list: what's stored, and what people see.</summary>
public sealed record SetupChoice(string Id, string Title);

/// <summary>A country or region Windows can be set to (its GeoID), which picks the Store, news and local content.</summary>
public sealed record HomeLocation(int Id, string Title);

/// <summary>
/// The lists the out-of-box settings choose from: Windows time zones, regional formats and home locations.
/// Each value is exactly what goes into the answer file.
/// </summary>
public static class SetupOptions
{
    /// <summary>Windows time zone IDs, with the names Windows shows for them.</summary>
    public static readonly IReadOnlyList<SetupChoice> TimeZones =
    [
        new("Hawaiian Standard Time", "(UTC-10:00) Hawaii"),
        new("Alaskan Standard Time", "(UTC-09:00) Alaska"),
        new("Pacific Standard Time", "(UTC-08:00) Pacific Time (US and Canada)"),
        new("US Mountain Standard Time", "(UTC-07:00) Arizona"),
        new("Mountain Standard Time", "(UTC-07:00) Mountain Time (US and Canada)"),
        new("Central Standard Time", "(UTC-06:00) Central Time (US and Canada)"),
        new("Canada Central Standard Time", "(UTC-06:00) Saskatchewan"),
        new("Central Standard Time (Mexico)", "(UTC-06:00) Guadalajara, Mexico City, Monterrey"),
        new("Eastern Standard Time", "(UTC-05:00) Eastern Time (US and Canada)"),
        new("SA Pacific Standard Time", "(UTC-05:00) Bogota, Lima, Quito"),
        new("Atlantic Standard Time", "(UTC-04:00) Atlantic Time (Canada)"),
        new("Newfoundland Standard Time", "(UTC-03:30) Newfoundland"),
        new("E. South America Standard Time", "(UTC-03:00) Brasilia"),
        new("Argentina Standard Time", "(UTC-03:00) Buenos Aires"),
        new("UTC", "(UTC) Coordinated Universal Time"),
        new("GMT Standard Time", "(UTC+00:00) Dublin, Edinburgh, Lisbon, London"),
        new("W. Europe Standard Time", "(UTC+01:00) Amsterdam, Berlin, Bern, Rome, Stockholm, Vienna"),
        new("Central Europe Standard Time", "(UTC+01:00) Belgrade, Bratislava, Budapest, Ljubljana, Prague"),
        new("Romance Standard Time", "(UTC+01:00) Brussels, Copenhagen, Madrid, Paris"),
        new("Central European Standard Time", "(UTC+01:00) Sarajevo, Skopje, Warsaw, Zagreb"),
        new("W. Central Africa Standard Time", "(UTC+01:00) West Central Africa"),
        new("GTB Standard Time", "(UTC+02:00) Athens, Bucharest"),
        new("FLE Standard Time", "(UTC+02:00) Helsinki, Kyiv, Riga, Sofia, Tallinn, Vilnius"),
        new("E. Europe Standard Time", "(UTC+02:00) Chisinau"),
        new("Egypt Standard Time", "(UTC+02:00) Cairo"),
        new("Israel Standard Time", "(UTC+02:00) Jerusalem"),
        new("South Africa Standard Time", "(UTC+02:00) Harare, Pretoria"),
        new("Turkey Standard Time", "(UTC+03:00) Istanbul"),
        new("Russian Standard Time", "(UTC+03:00) Moscow, St. Petersburg"),
        new("Arab Standard Time", "(UTC+03:00) Kuwait, Riyadh"),
        new("E. Africa Standard Time", "(UTC+03:00) Nairobi"),
        new("Arabian Standard Time", "(UTC+04:00) Abu Dhabi, Muscat"),
        new("Pakistan Standard Time", "(UTC+05:00) Islamabad, Karachi"),
        new("India Standard Time", "(UTC+05:30) Chennai, Kolkata, Mumbai, New Delhi"),
        new("Bangladesh Standard Time", "(UTC+06:00) Dhaka"),
        new("SE Asia Standard Time", "(UTC+07:00) Bangkok, Hanoi, Jakarta"),
        new("China Standard Time", "(UTC+08:00) Beijing, Chongqing, Hong Kong, Urumqi"),
        new("Singapore Standard Time", "(UTC+08:00) Kuala Lumpur, Singapore"),
        new("Taipei Standard Time", "(UTC+08:00) Taipei"),
        new("W. Australia Standard Time", "(UTC+08:00) Perth"),
        new("Tokyo Standard Time", "(UTC+09:00) Osaka, Sapporo, Tokyo"),
        new("Korea Standard Time", "(UTC+09:00) Seoul"),
        new("Cen. Australia Standard Time", "(UTC+09:30) Adelaide"),
        new("AUS Central Standard Time", "(UTC+09:30) Darwin"),
        new("E. Australia Standard Time", "(UTC+10:00) Brisbane"),
        new("AUS Eastern Standard Time", "(UTC+10:00) Canberra, Melbourne, Sydney"),
        new("Tasmania Standard Time", "(UTC+10:00) Hobart"),
        new("New Zealand Standard Time", "(UTC+12:00) Auckland, Wellington"),
    ];

    /// <summary>Regional formats (dates, numbers, currency) and display languages, as Windows names them.</summary>
    public static readonly IReadOnlyList<SetupChoice> Locales =
    [
        new("en-US", "English (United States)"),
        new("en-CA", "English (Canada)"),
        new("en-GB", "English (United Kingdom)"),
        new("en-AU", "English (Australia)"),
        new("en-NZ", "English (New Zealand)"),
        new("en-IE", "English (Ireland)"),
        new("en-IN", "English (India)"),
        new("en-ZA", "English (South Africa)"),
        new("en-SG", "English (Singapore)"),
        new("fr-CA", "French (Canada)"),
        new("fr-FR", "French (France)"),
        new("fr-BE", "French (Belgium)"),
        new("fr-CH", "French (Switzerland)"),
        new("de-DE", "German (Germany)"),
        new("de-AT", "German (Austria)"),
        new("de-CH", "German (Switzerland)"),
        new("es-ES", "Spanish (Spain)"),
        new("es-MX", "Spanish (Mexico)"),
        new("es-US", "Spanish (United States)"),
        new("it-IT", "Italian (Italy)"),
        new("nl-NL", "Dutch (Netherlands)"),
        new("nl-BE", "Dutch (Belgium)"),
        new("pt-BR", "Portuguese (Brazil)"),
        new("pt-PT", "Portuguese (Portugal)"),
        new("sv-SE", "Swedish (Sweden)"),
        new("nb-NO", "Norwegian Bokmål (Norway)"),
        new("da-DK", "Danish (Denmark)"),
        new("fi-FI", "Finnish (Finland)"),
        new("pl-PL", "Polish (Poland)"),
        new("ja-JP", "Japanese (Japan)"),
        new("ko-KR", "Korean (Korea)"),
        new("zh-CN", "Chinese (Simplified, China)"),
        new("zh-TW", "Chinese (Traditional, Taiwan)"),
    ];

    /// <summary>Home locations by GeoID (Microsoft's table of geographical locations).</summary>
    public static readonly IReadOnlyList<HomeLocation> HomeLocations =
    [
        new(244, "United States"),
        new(39, "Canada"),
        new(242, "United Kingdom"),
        new(12, "Australia"),
        new(183, "New Zealand"),
        new(68, "Ireland"),
        new(113, "India"),
        new(209, "South Africa"),
        new(215, "Singapore"),
        new(84, "France"),
        new(21, "Belgium"),
        new(223, "Switzerland"),
        new(94, "Germany"),
        new(14, "Austria"),
        new(217, "Spain"),
        new(166, "Mexico"),
        new(118, "Italy"),
        new(176, "Netherlands"),
        new(32, "Brazil"),
        new(193, "Portugal"),
        new(221, "Sweden"),
        new(177, "Norway"),
        new(61, "Denmark"),
        new(77, "Finland"),
        new(191, "Poland"),
        new(122, "Japan"),
        new(134, "Korea"),
        new(45, "China"),
        new(237, "Taiwan"),
    ];

    /// <summary>How setup handles the privacy settings screen.</summary>
    public static readonly IReadOnlyList<SetupChoice> PrivacyChoices =
    [
        new("off", "Skip the screen and turn the optional settings off"),
        new("recommended", "Skip the screen and use Microsoft's recommended settings"),
        new("ask", "Show the screen so the person at the PC chooses"),
    ];

    public static bool IsTimeZone(string id) => TimeZones.Any(t => t.Id == id);
}
