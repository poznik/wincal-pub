namespace WinCal.Core.Sources;

public sealed record ExchangeOptions
{
    /// <summary>Адрес сервера без схемы. URL собирается как https://{Server}/EWS/Exchange.asmx.</summary>
    public required string Server { get; init; }

    /// <summary>Основной SMTP-адрес ящика.</summary>
    public required string Email { get; init; }

    /// <summary>Доменный логин, обычно DOMAIN\user.</summary>
    public required string UserName { get; init; }

    public required string Password { get; init; }

    public bool VerifySsl { get; init; } = true;
}

public sealed record ICloudOptions
{
    public required string UserName { get; init; }

    /// <summary>Пароль для приложения, а не основной пароль Apple ID.</summary>
    public required string AppPassword { get; init; }

    public string RootUrl { get; init; } = "https://caldav.icloud.com";
}
