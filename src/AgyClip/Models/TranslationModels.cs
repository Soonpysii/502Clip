namespace AgyClip.Models;

public enum TranslationDirection
{
    ZhToEn,
    EnToZh
}

public sealed class TranslationProviderConfig
{
    public bool UseCustomApi { get; set; }
    public string? ApiBaseUrl { get; set; }
    public string? ApiKey { get; set; }
    public string? ApiModel { get; set; }

    public static TranslationProviderConfig FromSettings(AppSettings settings) => new()
    {
        UseCustomApi = settings.TranslationUseCustomApi,
        ApiBaseUrl = settings.TranslationApiBaseUrl,
        ApiKey = settings.TranslationApiKey,
        ApiModel = settings.TranslationApiModel
    };
}

public sealed class TranslationResult
{
    public bool Success { get; init; }
    public string SourceText { get; init; } = string.Empty;
    public string TranslatedText { get; init; } = string.Empty;
    public TranslationDirection Direction { get; init; }
    public string ProviderName { get; init; } = string.Empty;
    public bool FromCache { get; init; }
    public string? ErrorMessage { get; init; }

    public static TranslationResult Ok(
        string sourceText,
        string translatedText,
        TranslationDirection direction,
        string providerName,
        bool fromCache = false) => new()
    {
        Success = true,
        SourceText = sourceText,
        TranslatedText = translatedText,
        Direction = direction,
        ProviderName = providerName,
        FromCache = fromCache
    };

    public static TranslationResult Fail(
        string sourceText,
        TranslationDirection direction,
        string errorMessage) => new()
    {
        Success = false,
        SourceText = sourceText,
        Direction = direction,
        ErrorMessage = errorMessage
    };
}

public sealed class TranslationHistoryEntry
{
    public string Id { get; set; } = string.Empty;
    public string SourceText { get; set; } = string.Empty;
    public string TranslatedText { get; set; } = string.Empty;
    public TranslationDirection Direction { get; set; }
    public long CreatedAtUnixMs { get; set; }
}
