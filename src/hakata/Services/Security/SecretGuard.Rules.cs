using System;
using System.Buffers;
using System.Text.RegularExpressions;

namespace Hakata.Services;

public static partial class SecretGuard
{
    enum ExtraValidator
    {
        None = 0,
        JwtHeader = 1,
        BasicAuthBase64 = 2,
        LuhnCard = 3,
    }

    readonly record struct Rule(
        Regex Pattern,
        string Kind,
        string KindKey,
        bool CheckPlaceholderGroup,
        bool RequireTokenShape,
        bool AllowPlainLowercasePassword = false,
        bool RequireDigit = false,
        bool IgnoreCodeExpressions = false,
        bool MaskGroup1 = false,
        string? SingleSubstring = null,
        SearchValues<string>? MultiSubstring = null,
        StringComparison SubstringComparison = StringComparison.Ordinal,
        ExtraValidator Validator = ExtraValidator.None,
        SecretProtectionLevel MinLevel = SecretProtectionLevel.Standard,
        int MinLength = 8);

    static SearchValues<string> Ord(params string[] values) =>
        SearchValues.Create(values, StringComparison.Ordinal);

    static SearchValues<string> OrdIgnoreCase(params string[] values) =>
        SearchValues.Create(values, StringComparison.OrdinalIgnoreCase);

    // Case-sensitive SIMD/Aho-Corasick gate covering all ordinal rare-prefix rules in one vectorized pass.
    static readonly SearchValues<string> GlobalRarePrefixOrdinal = Ord(
        "-----BEGIN ", "PuTTY-User-Key-File-", "AGE-SECRET-KEY-1", "gAAAAA", ".local.", ".public.", "hvs.", "hvb.",
        "sk-ant-", "sk-or-", "sk-", "AIza", "ya29.", "hf_", "gsk_", "r8_", "pplx-", "xai-", "pa-", "nvapi-",
        "pcsk_", "csk-", "dapi", "lsv2_", "wandb_v1_", "tvly-", "fc-", "op-", "sess-", "sk_",
        "eyJ",
        "ghp_", "gho_", "ghu_", "ghs_", "ghr_", "github_pat_",
        "glpat-", "gloas-", "glimt-", "gldt-", "glptt-", "glrt-",
        "ATATT3xFfGF0", "xoxb-", "xoxa-", "xoxp-", "xoxr-", "xoxs-", ":AA",
        "AKIA", "ASIA", "AROA", "AIDA", "ANPA", "ANVA", "APKA", "IQoJb3JpZ2lu", "FwoGZXIvYXdz",
        "cfut_", "cfat_", "sk_live_", "sk_test_", "rk_live_", "rk_test_", "whsec_",
        "npm_", "pypi-", "oy2", "dckr_pat_", "rubygems_", "cio",
        "SG.", "re_", "key-", "-us", "SK", "pat-na1-", "pat-eu1-",
        "sbp_", "sb_secret_", "lin_api_", "ntn_", "secret_", "_v1_", "vck_", "vercel_",
        "fo1_", "fm1_", "fm2_", "pscale_", "napi_", "rnd_", "glc_", "glsa_", "sntrys_", "sntryu_",
        "NRAK-", "shpat_", "shpca_", "shppa_", "shpss_", "PMAK-", "ops_eyJ", "dp.", "tskey-");

    // Case-insensitive SIMD gate for the few rare-prefix rules that match case-insensitively.
    static readonly SearchValues<string> GlobalRarePrefixIgnoreCase = OrdIgnoreCase(
        "bearer", "curl", "hooks.slack.com", "webhooks/", "machine");

    static readonly Rule[] RarePrefixOrdinalRules =
    [
        // Private keys & cryptographic secrets (full block capture so masking never leaks the body)
        new(PrivateKeyBlockRegex(), "private key", "Services_Secret_PrivateKey", false, false, SingleSubstring: "-----BEGIN ", MinLength: 27),
        new(PuTTyPrivateKeyRegex(), "PuTTY private key", "Services_Secret_PuttyPrivateKey", false, false, SingleSubstring: "PuTTY-User-Key-File-", MinLength: 22),
        new(AgeSecretKeyRegex(), "Age secret key", "Services_Secret_AgeSecretKey", false, false, SingleSubstring: "AGE-SECRET-KEY-1", MinLength: 74),
        new(FernetTokenRegex(), "Fernet encryption key", "Services_Secret_FernetKey", false, false, SingleSubstring: "gAAAAA", MinLength: 36),
        new(PasetoTokenRegex(), "PASETO auth token", "Services_Secret_PasetoToken", false, false, MultiSubstring: Ord(".local.", ".public."), MinLength: 29),
        new(VaultTokenRegex(), "HashiCorp Vault token", "Services_Secret_VaultToken", false, false, MultiSubstring: Ord("hvs.", "hvb."), MinLength: 24),

        // AI & ML provider keys
        new(AnthropicKeyRegex(), "Anthropic API key", "Services_Secret_AnthropicKey", true, true, SingleSubstring: "sk-ant-", MinLength: 27),
        new(OpenRouterKeyRegex(), "OpenRouter API key", "Services_Secret_OpenRouterKey", true, true, SingleSubstring: "sk-or-", MinLength: 26),
        new(OpenAiKeyRegex(), "AI API key", "Services_Secret_AiApiKey", true, true, SingleSubstring: "sk-", MinLength: 23),
        new(GoogleApiKeyRegex(), "Google / Gemini API key", "Services_Secret_GoogleApiKey", true, true, SingleSubstring: "AIza", MinLength: 34),
        new(GoogleOAuthTokenRegex(), "Google OAuth token", "Services_Secret_GoogleOAuthToken", true, true, SingleSubstring: "ya29.", MinLength: 25),
        new(HuggingFaceTokenRegex(), "Hugging Face token", "Services_Secret_HuggingFaceToken", true, true, SingleSubstring: "hf_", MinLength: 23),
        new(GroqKeyRegex(), "Groq API key", "Services_Secret_GroqKey", true, true, SingleSubstring: "gsk_", MinLength: 24),
        new(ReplicateTokenRegex(), "Replicate API token", "Services_Secret_ReplicateToken", true, true, SingleSubstring: "r8_", MinLength: 23),
        new(PerplexityKeyRegex(), "Perplexity API key", "Services_Secret_PerplexityKey", true, true, SingleSubstring: "pplx-", MinLength: 25),
        new(XaiKeyRegex(), "xAI API key", "Services_Secret_XaiKey", true, true, SingleSubstring: "xai-", MinLength: 24),
        new(VoyageKeyRegex(), "Voyage AI API key", "Services_Secret_VoyageKey", true, true, SingleSubstring: "pa-", MinLength: 23),
        new(NvidiaKeyRegex(), "NVIDIA API key", "Services_Secret_NvidiaKey", true, true, SingleSubstring: "nvapi-", MinLength: 26),
        new(PineconeKeyRegex(), "Pinecone API key", "Services_Secret_PineconeKey", true, true, SingleSubstring: "pcsk_", MinLength: 25),
        new(CerebrasKeyRegex(), "Cerebras API key", "Services_Secret_CerebrasKey", true, true, SingleSubstring: "csk-", MinLength: 24),
        new(DatabricksTokenRegex(), "Databricks token", "Services_Secret_DatabricksToken", true, true, SingleSubstring: "dapi", MinLength: 36),
        new(LangSmithKeyRegex(), "LangSmith API key", "Services_Secret_LangSmithKey", false, false, SingleSubstring: "lsv2_", MinLength: 50),
        new(WandbKeyRegex(), "Weights & Biases key", "Services_Secret_WandbKey", true, true, SingleSubstring: "wandb_v1_", MinLength: 29),
        new(TavilyKeyRegex(), "Tavily API key", "Services_Secret_TavilyKey", true, true, SingleSubstring: "tvly-", MinLength: 25),
        new(FirecrawlKeyRegex(), "Firecrawl API key", "Services_Secret_FirecrawlKey", false, false, SingleSubstring: "fc-", MinLength: 27),
        new(OpperKeyRegex(), "Opper API key", "Services_Secret_OpperKey", true, true, SingleSubstring: "op-", MinLength: 23),
        new(SessionSkKeyRegex(), "AI session token", "Services_Secret_AiSessionToken", true, true, SingleSubstring: "sess-", MinLength: 25),
        new(UnderscoreSkKeyRegex(), "API key", "Services_Secret_ApiKey", true, false, SingleSubstring: "sk_", MinLength: 35),

        // JWT & JWE
        new(JweRegex(), "encrypted JWT (JWE) token", "Services_Secret_JweToken", false, false, SingleSubstring: "eyJ", Validator: ExtraValidator.JwtHeader, MinLength: 24),
        new(JwtRegex(), "JWT / login token", "Services_Secret_JwtToken", false, false, SingleSubstring: "eyJ", Validator: ExtraValidator.JwtHeader, MinLength: 20),

        // VCS, CI/CD, cloud, SaaS & messaging tokens
        new(GitHubTokenRegex(), "GitHub token", "Services_Secret_GitHubToken", true, false, MultiSubstring: Ord("ghp_", "gho_", "ghu_", "ghs_", "ghr_", "github_pat_"), MinLength: 24),
        new(GitLabTokenRegex(), "GitLab token", "Services_Secret_GitLabToken", true, false, MultiSubstring: Ord("glpat-", "gloas-", "glimt-", "gldt-", "glptt-", "glrt-"), MinLength: 22),
        new(AtlassianTokenRegex(), "Atlassian API token", "Services_Secret_AtlassianToken", true, false, SingleSubstring: "ATATT3xFfGF0", MinLength: 32),
        new(SlackTokenRegex(), "Slack token", "Services_Secret_SlackToken", true, false, MultiSubstring: Ord("xoxb-", "xoxa-", "xoxp-", "xoxr-", "xoxs-"), MinLength: 15),
        new(TelegramBotTokenRegex(), "Telegram bot token", "Services_Secret_TelegramToken", false, false, SingleSubstring: ":AA", MinLength: 41),
        new(AwsAccessKeyRegex(), "AWS access key", "Services_Secret_AwsAccessKey", false, false, MultiSubstring: Ord("AKIA", "ASIA", "AROA", "AIDA", "ANPA", "ANVA", "APKA"), MinLength: 20),
        new(AwsSessionTokenRegex(), "AWS session token", "Services_Secret_AwsSessionToken", false, false, MultiSubstring: Ord("IQoJb3JpZ2lu", "FwoGZXIvYXdz"), MinLength: 72),
        new(CloudflareTokenRegex(), "Cloudflare API token", "Services_Secret_CloudflareToken", true, true, MultiSubstring: Ord("cfut_", "cfat_"), MinLength: 25),
        new(StripeKeyRegex(), "Stripe API key", "Services_Secret_StripeKey", true, false, MultiSubstring: Ord("sk_live_", "sk_test_", "rk_live_", "rk_test_"), MinLength: 24),
        new(WebhookSecretRegex(), "webhook signing secret", "Services_Secret_WebhookSecret", true, false, SingleSubstring: "whsec_", MinLength: 26),
        new(PackageTokenRegex(), "package registry token", "Services_Secret_PackageToken", true, false, MultiSubstring: Ord("npm_", "pypi-", "oy2", "dckr_pat_", "rubygems_", "cio"), MinLength: 24),
        new(SendGridKeyRegex(), "SendGrid API key", "Services_Secret_SendGridKey", true, false, SingleSubstring: "SG.", MinLength: 36),
        new(ResendKeyRegex(), "Resend API key", "Services_Secret_ResendKey", true, true, RequireDigit: true, SingleSubstring: "re_", MinLength: 23),
        new(MailgunKeyRegex(), "Mailgun API key", "Services_Secret_MailgunKey", false, false, SingleSubstring: "key-", MinLength: 36),
        new(MailchimpKeyRegex(), "Mailchimp API key", "Services_Secret_MailchimpKey", false, false, SingleSubstring: "-us", MinLength: 36),
        new(TwilioKeyRegex(), "Twilio API key", "Services_Secret_TwilioKey", true, true, RequireDigit: true, SingleSubstring: "SK", MinLength: 34),
        new(HubSpotTokenRegex(), "HubSpot token", "Services_Secret_HubSpotToken", false, false, MultiSubstring: Ord("pat-na1-", "pat-eu1-"), MinLength: 44),
        new(SupabaseKeyRegex(), "Supabase token", "Services_Secret_SupabaseToken", true, false, MultiSubstring: Ord("sbp_", "sb_secret_"), MinLength: 30),
        new(LinearKeyRegex(), "Linear API key", "Services_Secret_LinearKey", true, false, SingleSubstring: "lin_api_", MinLength: 38),
        new(NotionTokenRegex(), "Notion token", "Services_Secret_NotionToken", true, false, MultiSubstring: Ord("ntn_", "secret_"), MinLength: 34),
        new(DigitalOceanTokenRegex(), "DigitalOcean token", "Services_Secret_DigitalOceanToken", false, false, SingleSubstring: "_v1_", MinLength: 71),
        new(VercelTokenRegex(), "Vercel token", "Services_Secret_VercelToken", true, true, MultiSubstring: Ord("vck_", "vercel_"), MinLength: 24),
        new(FlyTokenRegex(), "Fly.io token", "Services_Secret_FlyToken", true, true, MultiSubstring: Ord("fo1_", "fm1_", "fm2_"), MinLength: 24),
        new(PlanetScaleTokenRegex(), "PlanetScale token", "Services_Secret_PlanetScaleToken", true, false, SingleSubstring: "pscale_", MinLength: 30),
        new(NeonKeyRegex(), "Neon API key", "Services_Secret_NeonKey", true, true, SingleSubstring: "napi_", MinLength: 25),
        new(RenderKeyRegex(), "Render API key", "Services_Secret_RenderKey", true, true, SingleSubstring: "rnd_", MinLength: 24),
        new(GrafanaTokenRegex(), "Grafana token", "Services_Secret_GrafanaToken", true, false, MultiSubstring: Ord("glc_", "glsa_"), MinLength: 24),
        new(SentryTokenRegex(), "Sentry token", "Services_Secret_SentryToken", true, false, MultiSubstring: Ord("sntrys_", "sntryu_"), MinLength: 27),
        new(NewRelicKeyRegex(), "New Relic API key", "Services_Secret_NewRelicKey", false, false, SingleSubstring: "NRAK-", MinLength: 32),
        new(ShopifyTokenRegex(), "Shopify token", "Services_Secret_ShopifyToken", false, false, MultiSubstring: Ord("shpat_", "shpca_", "shppa_", "shpss_"), MinLength: 38),
        new(PostmanKeyRegex(), "Postman API key", "Services_Secret_PostmanKey", false, false, SingleSubstring: "PMAK-", MinLength: 64),
        new(OnePasswordTokenRegex(), "1Password token", "Services_Secret_OnePasswordToken", false, false, SingleSubstring: "ops_eyJ", MinLength: 27),
        new(DopplerTokenRegex(), "Doppler token", "Services_Secret_DopplerToken", true, false, SingleSubstring: "dp.", MinLength: 26),
        new(TailscaleKeyRegex(), "Tailscale key", "Services_Secret_TailscaleKey", true, false, SingleSubstring: "tskey-", MinLength: 26),
    ];

    static readonly Rule[] RarePrefixIgnoreCaseRules =
    [
        new(CurlCredentialsRegex(), "curl credentials", "Services_Secret_CurlCredentials", true, false, MaskGroup1: true, SingleSubstring: "curl", SubstringComparison: StringComparison.OrdinalIgnoreCase, MinLength: 14),
        new(BearerTokenRegex(), "Bearer token", "Services_Secret_BearerToken", true, true, MaskGroup1: true, SingleSubstring: "bearer", SubstringComparison: StringComparison.OrdinalIgnoreCase, MinLength: 19),
        new(SlackWebhookRegex(), "Slack webhook URL", "Services_Secret_SlackWebhook", false, false, SingleSubstring: "hooks.slack.com", SubstringComparison: StringComparison.OrdinalIgnoreCase, MinLength: 48),
        new(DiscordWebhookRegex(), "Discord webhook URL", "Services_Secret_DiscordWebhook", false, false, SingleSubstring: "webhooks/", SubstringComparison: StringComparison.OrdinalIgnoreCase, MinLength: 55),
        new(NetrcPasswordRegex(), "netrc password", "Services_Secret_NetrcPassword", true, false, MaskGroup1: true, SingleSubstring: "machine", SubstringComparison: StringComparison.OrdinalIgnoreCase, MinLength: 24),
    ];

    static readonly Rule[] KeyValueRules =
    [
        new(AuthHeaderRegex(), "Authorization header token", "Services_Secret_AuthHeaderToken", true, false, MaskGroup1: true, SingleSubstring: "authorization", SubstringComparison: StringComparison.OrdinalIgnoreCase, MinLength: 26),
        new(CustomApiHeaderRegex(), "API key header", "Services_Secret_ApiKeyHeader", true, true, MaskGroup1: true, SingleSubstring: ":", MinLength: 18),
        new(AzureSasTokenRegex(), "Azure SAS token", "Services_Secret_AzureSasToken", true, false, MaskGroup1: true, SingleSubstring: "sig=", SubstringComparison: StringComparison.OrdinalIgnoreCase, MinLength: 28),
        new(GcpServiceAccountKeyRegex(), "GCP service account key", "Services_Secret_GcpServiceAccountKey", true, false, MaskGroup1: true, SingleSubstring: "service_account", SubstringComparison: StringComparison.OrdinalIgnoreCase, MinLength: 50),
        new(NpmrcAuthTokenRegex(), "npmrc auth token", "Services_Secret_NpmrcToken", true, false, MaskGroup1: true, SingleSubstring: "_authToken", SubstringComparison: StringComparison.OrdinalIgnoreCase, MinLength: 19),
        new(DockerAuthConfigRegex(), "Docker registry credentials", "Services_Secret_DockerCredentials", true, false, MaskGroup1: true, SingleSubstring: "\"auth\"", SubstringComparison: StringComparison.OrdinalIgnoreCase, Validator: ExtraValidator.BasicAuthBase64, MinLength: 24),
        new(UrlWithUserPassRegex(), "URL with embedded credentials", "Services_Secret_UrlCredentials", true, false, MaskGroup1: true, SingleSubstring: "://", MinLength: 12),
        new(UrlWithTokenRegex(), "URL with embedded token", "Services_Secret_UrlEmbeddedToken", true, true, MaskGroup1: true, SingleSubstring: "://", MinLength: 24),
        new(SecretQueryParamRegex(), "token in URL", "Services_Secret_TokenInUrl", true, false, MaskGroup1: true, SingleSubstring: "=", MinLength: 18),
        new(ConnectionStringSecretRegex(), "connection string secret", "Services_Secret_ConnectionString", true, false, IgnoreCodeExpressions: true, MaskGroup1: true, SingleSubstring: "=", MinLength: 10),
        new(EnvSecretAssignmentRegex(), "secret or token assignment", "Services_Secret_Assignment", true, false, AllowPlainLowercasePassword: true, IgnoreCodeExpressions: true, MaskGroup1: true, SingleSubstring: "=", MinLength: 17),
        new(NamedSecretAssignmentRegex(), "secret or token assignment", "Services_Secret_Assignment", true, false, AllowPlainLowercasePassword: true, IgnoreCodeExpressions: true, MaskGroup1: true, MultiSubstring: Ord(":", "="), MinLength: 15),
    ];

    static readonly Rule[] DiscordRules =
    [
        new(DiscordTokenRegex(), "Discord token", "Services_Secret_DiscordToken", false, false, SingleSubstring: ".", MinLength: 58),
    ];

    static readonly Rule[] StrictRules =
    [
        new(PaymentCardRegex(), "payment card number", "Services_Secret_PaymentCard", false, false, Validator: ExtraValidator.LuhnCard, MinLevel: SecretProtectionLevel.Strict, MinLength: 13),
        new(BitcoinWifKeyRegex(), "crypto wallet private key", "Services_Secret_CryptoPrivateKey", false, true, RequireDigit: true, MinLevel: SecretProtectionLevel.Strict, MinLength: 51),
        new(HexCryptoPrivateKeyRegex(), "crypto wallet private key", "Services_Secret_CryptoPrivateKey", true, false, MaskGroup1: true, SingleSubstring: "0x", SubstringComparison: StringComparison.OrdinalIgnoreCase, MinLevel: SecretProtectionLevel.Strict, MinLength: 70),
    ];

    static bool MatchesPreFilter(ReadOnlySpan<char> scan, in Rule rule)
    {
        if (scan.Length < rule.MinLength)
            return false;
        if (rule.SingleSubstring is { } sub)
            return scan.Contains(sub.AsSpan(), rule.SubstringComparison);
        if (rule.MultiSubstring is { } multi)
            return scan.ContainsAny(multi);
        return true;
    }

    [GeneratedRegex(@"^[A-Za-z_]\w*(?:\??\.[A-Za-z_]\w*)*\(|^[A-Za-z_]+(?:\??\.[A-Za-z_]+)+$", RegexOptions.CultureInvariant, 50)]
    private static partial Regex CodeExpressionRegex();

    [GeneratedRegex(@"-----BEGIN (?:[A-Z0-9 ]+ )?(?:PRIVATE KEY|OPENSSH PRIVATE KEY|PGP PRIVATE KEY BLOCK)-----(?:[\s\S]{0,65536}?-----END (?:[A-Z0-9 ]+ )?(?:PRIVATE KEY|OPENSSH PRIVATE KEY|PGP PRIVATE KEY BLOCK)-----|(?:[ \t]*\r?\n(?:[A-Za-z0-9-]+:[^\r\n]*|[ \t]*(?=\r?\n(?:[A-Za-z0-9-]+:[^\r\n]*|[A-Za-z0-9+/=]{8,}))|=[A-Za-z0-9+/]{4}|[A-Za-z0-9+/= \t]{16,}|[A-Za-z0-9+/]{1,15}={1,2})){1,1000})?", RegexOptions.CultureInvariant, 100)]
    private static partial Regex PrivateKeyBlockRegex();

    [GeneratedRegex(@"PuTTY-User-Key-File-[23]:[^\r\n]*(?:\r?\n[\s\S]{0,65536}?Private-MAC:\s*[0-9a-fA-F]+|(?:[ \t]*\r?\n(?:[A-Za-z0-9-]+:[^\r\n]*|[A-Za-z0-9+/= \t]{16,}))*)", RegexOptions.CultureInvariant, 100)]
    private static partial Regex PuTTyPrivateKeyRegex();

    [GeneratedRegex(@"\bAGE-SECRET-KEY-1[0-9A-Z]{58}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex AgeSecretKeyRegex();

    [GeneratedRegex(@"\bgAAAAA[A-Za-z0-9_-]{30,}={0,2}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex FernetTokenRegex();

    [GeneratedRegex(@"\bv[1-4]\.(?:local|public)\.[A-Za-z0-9_-]{20,}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex PasetoTokenRegex();

    [GeneratedRegex(@"\b(?:hvs|hvb)\.[A-Za-z0-9_-]{20,}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex VaultTokenRegex();

    [GeneratedRegex(@"\b(sk-ant-(?:api\d{2}-|admin\d{2}-)?[A-Za-z0-9_-]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex AnthropicKeyRegex();

    [GeneratedRegex(@"\b(sk-or-(?:v1-)?[A-Za-z0-9_-]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex OpenRouterKeyRegex();

    [GeneratedRegex(@"\b(sk-(?:proj-|svcacct-|admin-|None-)?[A-Za-z0-9_-]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex OpenAiKeyRegex();

    [GeneratedRegex(@"\b(AIza[0-9A-Za-z_-]{30,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"\b(ya29\.[0-9A-Za-z_-]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex GoogleOAuthTokenRegex();

    [GeneratedRegex(@"\b(hf_[A-Za-z0-9]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex HuggingFaceTokenRegex();

    [GeneratedRegex(@"\b(gsk_[A-Za-z0-9]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex GroqKeyRegex();

    [GeneratedRegex(@"\b(r8_[A-Za-z0-9]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex ReplicateTokenRegex();

    [GeneratedRegex(@"\b(pplx-[A-Za-z0-9]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex PerplexityKeyRegex();

    [GeneratedRegex(@"\b(xai-[A-Za-z0-9]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex XaiKeyRegex();

    [GeneratedRegex(@"\b(pa-[A-Za-z0-9_-]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex VoyageKeyRegex();

    [GeneratedRegex(@"\b(nvapi-[A-Za-z0-9_-]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex NvidiaKeyRegex();

    [GeneratedRegex(@"\b(pcsk_[A-Za-z0-9_]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex PineconeKeyRegex();

    [GeneratedRegex(@"\b(csk-[A-Za-z0-9]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex CerebrasKeyRegex();

    [GeneratedRegex(@"\b(dapi[0-9a-f]{32}(?:-\d+)?)\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex DatabricksTokenRegex();

    [GeneratedRegex(@"\blsv2_(?:pt|sk)_[0-9a-fA-F]{32}_[0-9a-fA-F]{10}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex LangSmithKeyRegex();

    [GeneratedRegex(@"\b(wandb_v1_[A-Za-z0-9_]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex WandbKeyRegex();

    [GeneratedRegex(@"\b(tvly-(?:dev-|prod-)?[A-Za-z0-9]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex TavilyKeyRegex();

    [GeneratedRegex(@"\bfc-[0-9a-fA-F]{24,}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex FirecrawlKeyRegex();

    [GeneratedRegex(@"\b(op-(?:mak-)?[A-Za-z0-9]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex OpperKeyRegex();

    [GeneratedRegex(@"\b(sess-[A-Za-z0-9]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex SessionSkKeyRegex();

    [GeneratedRegex(@"\b(sk_[0-9a-fA-F]{32,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex UnderscoreSkKeyRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]*\.[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex JweRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{4,}\.eyJ[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"\bAuthorization[""']?\s*[:=]\s*[""']?(?:Bearer|Basic|Token|ApiKey|Bot|Digest|AWS4-HMAC-SHA256)\s+([A-Za-z0-9._~+/=-]{8,})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex AuthHeaderRegex();

    [GeneratedRegex(@"\b(?:x-api-key|x-auth-token|x-access-token|x-session-token|x-csrf-token|x-xsrf-token|x-functions-key|x-goog-api-key|x-amz-security-token|ocp-apim-subscription-key|xi-api-key|private-token)[""']?\s*:\s*[""']?([A-Za-z0-9._~+/=-]{8,})[""']?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex CustomApiHeaderRegex();

    [GeneratedRegex(@"(?:^|\s)curl\b[^\r\n]{0,240}\s(?:(?:-u|--user|-U|--proxy-user)\s+[""']?([^\s:""']+:[^\s""']+)[""']?|--oauth2-bearer\s+[""']?([A-Za-z0-9._~+/=-]{10,})[""']?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex CurlCredentialsRegex();

    [GeneratedRegex(@"\bBearer\s+([A-Za-z0-9._~+/=-]{12,})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"\b((?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{22,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"\b(gl(?:pat|oas|imt|dt|ptt|rt)-[A-Za-z0-9_-]{16,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex GitLabTokenRegex();

    [GeneratedRegex(@"\b(ATATT3xFfGF0[A-Za-z0-9_=-]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex AtlassianTokenRegex();

    [GeneratedRegex(@"\b(xox[baprs]-[A-Za-z0-9-]{10,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex SlackTokenRegex();

    [GeneratedRegex(@"https://hooks\.slack\.com/services/T[A-Z0-9]+/B[A-Z0-9]+/[A-Za-z0-9]{16,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex SlackWebhookRegex();

    [GeneratedRegex(@"\b[MNO][A-Za-z0-9]{23,27}\.[A-Za-z0-9_-]{6}\.[A-Za-z0-9_-]{27,}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex DiscordTokenRegex();

    [GeneratedRegex(@"https://discord(?:app)?\.com/api/webhooks/\d+/[A-Za-z0-9_-]{20,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex DiscordWebhookRegex();

    [GeneratedRegex(@"(?<!\d)\d{8,12}:AA[A-Za-z0-9_-]{30,}", RegexOptions.CultureInvariant, 50)]
    private static partial Regex TelegramBotTokenRegex();

    [GeneratedRegex(@"\b(?:AKIA|ASIA|AROA|AIDA|ANPA|ANVA|APKA)[0-9A-Z]{16}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"\b(?:IQoJb3JpZ2lu|FwoGZXIvYXdz)[A-Za-z0-9+/=]{60,}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex AwsSessionTokenRegex();

    [GeneratedRegex(@"(?:[?&]|\b)(?:sv=\d{4}-\d{2}-\d{2}&[^&\s]{1,240}&sig=|sig=)([A-Za-z0-9%+/=]{24,})(?=&|$|\s|[""'])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex AzureSasTokenRegex();

    [GeneratedRegex(@"""type""\s*:\s*""service_account""[\s\S]{0,600}?""private_key_id""\s*:\s*""([0-9a-fA-F]{24,})""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex GcpServiceAccountKeyRegex();

    [GeneratedRegex(@"\b(cf[ua]t_[A-Za-z0-9_-]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex CloudflareTokenRegex();

    [GeneratedRegex(@"\b((?:sk|rk)_(?:live|test)_[A-Za-z0-9]{16,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex StripeKeyRegex();

    [GeneratedRegex(@"\b(whsec_[A-Za-z0-9+/=]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex WebhookSecretRegex();

    [GeneratedRegex(@"\b(npm_[A-Za-z0-9]{20,}|pypi-[A-Za-z0-9_-]{20,}|oy2[a-z0-9]{40,}|dckr_pat_[A-Za-z0-9_-]{20,}|rubygems_[0-9a-f]{40,}|cio[A-Za-z0-9]{25,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex PackageTokenRegex();

    [GeneratedRegex(@"\b(SG\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex SendGridKeyRegex();

    [GeneratedRegex(@"\b(re_[A-Za-z0-9_]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex ResendKeyRegex();

    [GeneratedRegex(@"\bkey-[0-9a-fA-F]{32}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex MailgunKeyRegex();

    [GeneratedRegex(@"\b[0-9a-f]{32}-us\d{1,2}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex MailchimpKeyRegex();

    [GeneratedRegex(@"\b(SK[0-9a-fA-F]{32})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex TwilioKeyRegex();

    [GeneratedRegex(@"\bpat-(?:na|eu)1-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex HubSpotTokenRegex();

    [GeneratedRegex(@"\b(sbp_[0-9a-fA-F]{40}|sb_secret_[A-Za-z0-9_-]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex SupabaseKeyRegex();

    [GeneratedRegex(@"\b(lin_api_[A-Za-z0-9]{30,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex LinearKeyRegex();

    [GeneratedRegex(@"\b(ntn_[A-Za-z0-9]{30,}|secret_[A-Za-z0-9]{35,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex NotionTokenRegex();

    [GeneratedRegex(@"\bdo[por]_v1_[0-9a-fA-F]{64}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex DigitalOceanTokenRegex();

    [GeneratedRegex(@"\b(vck_[A-Za-z0-9]{20,}|vercel_[A-Za-z0-9_]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex VercelTokenRegex();

    [GeneratedRegex(@"\b(fo1_[A-Za-z0-9_-]{20,}|fm[12]_[A-Za-z0-9+/=_-]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex FlyTokenRegex();

    [GeneratedRegex(@"\b(pscale_(?:tkn|pw|oauth)_[A-Za-z0-9_=-]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex PlanetScaleTokenRegex();

    [GeneratedRegex(@"\b(napi_[A-Za-z0-9]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex NeonKeyRegex();

    [GeneratedRegex(@"\b(rnd_[A-Za-z0-9]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex RenderKeyRegex();

    [GeneratedRegex(@"\b(glc_[A-Za-z0-9+/=]{20,}|glsa_[A-Za-z0-9_]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex GrafanaTokenRegex();

    [GeneratedRegex(@"\b(sntrys_[A-Za-z0-9+/=]{20,}|sntryu_[A-Za-z0-9]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex SentryTokenRegex();

    [GeneratedRegex(@"\bNRAK-[A-Z0-9]{27}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex NewRelicKeyRegex();

    [GeneratedRegex(@"\bshp(?:at|ca|pa|ss)_[0-9a-fA-F]{32}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex ShopifyTokenRegex();

    [GeneratedRegex(@"\bPMAK-[0-9a-fA-F]{24}-[0-9a-fA-F]{34}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex PostmanKeyRegex();

    [GeneratedRegex(@"\bops_eyJ[A-Za-z0-9+/=_-]{20,}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex OnePasswordTokenRegex();

    [GeneratedRegex(@"\b(dp\.(?:pt|st)\.[A-Za-z0-9_-]{20,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex DopplerTokenRegex();

    [GeneratedRegex(@"\b(tskey-(?:auth|api|client)-[A-Za-z0-9_-]{16,})\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex TailscaleKeyRegex();

    [GeneratedRegex(@"(?:^|[\r\n])\s*(?://[^\s:]+:)?_authToken\s*=\s*[""']?([^\s""'#]{8,})[""']?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex NpmrcAuthTokenRegex();

    [GeneratedRegex(@"\bmachine\s+\S+[^\r\n]{0,120}\bpassword\s+[""']?([^\s""']{6,})[""']?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex NetrcPasswordRegex();

    [GeneratedRegex(@"""auth""\s*:\s*""([A-Za-z0-9+/=]{16,})""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex DockerAuthConfigRegex();

    [GeneratedRegex(@"\b[a-z][a-z0-9+.-]{1,15}://[^\s/:@]+:([^\s/@]+)@[^\s/]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex UrlWithUserPassRegex();

    [GeneratedRegex(@"\b[a-z][a-z0-9+.-]{1,15}://([A-Za-z0-9._~+-]{16,})@[^\s/]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex UrlWithTokenRegex();

    [GeneratedRegex(@"[?&](?:access_token|id_token|refresh_token|api_key|apikey|x-api-key|token|secret|client_secret|password|passwd|auth|auth_token|session_id|sid|jwt|private_key|bot_token|signature|sig)=([A-Za-z0-9._~%+/=-]{12,})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex SecretQueryParamRegex();

    [GeneratedRegex(@"(?:^|[;\s])(?:Password|Pwd|AccountKey|SharedAccessKey|SharedAccessSignature)\s*=\s*[""']?([^;\r\n""'\s]{6,})[""']?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex ConnectionStringSecretRegex();

    [GeneratedRegex(@"\b[A-Z0-9_]*(?:API_KEY|SECRET_KEY|ACCESS_TOKEN|REFRESH_TOKEN|AUTH_TOKEN|SESSION_TOKEN|LOGIN_TOKEN|PRIVATE_KEY|CLIENT_SECRET|SIGNING_SECRET|WEBHOOK_SECRET|JWT_SECRET|SERVICE_ROLE_KEY|SECRET_ACCESS_KEY|PASSWORD|BOT_TOKEN)[A-Z0-9_]*\s*=\s*[""']?([^\s""',;}{]{8,})[""']?", RegexOptions.CultureInvariant, 50)]
    private static partial Regex EnvSecretAssignmentRegex();

    [GeneratedRegex(@"(?:api[_-]?key|secret[_-]?key|access[_-]?token|refresh[_-]?token|auth[_-]?token|session[_-]?token|id[_-]?token|login[_-]?token|oauth[_-]?token|bearer[_-]?token|personal[_-]?access[_-]?token|client[_-]?secret|private[_-]?key|signing[_-]?key|signing[_-]?secret|webhook[_-]?secret|jwt[_-]?secret|session[_-]?secret|cookie[_-]?secret|app[_-]?secret|encryption[_-]?key|master[_-]?key|service[_-]?role[_-]?key|bot[_-]?token|openai[_-]?api[_-]?key|anthropic[_-]?api[_-]?key|gemini[_-]?api[_-]?key|aws[_-]?secret[_-]?access[_-]?key|github[_-]?token|gitlab[_-]?token|telegram[_-]?token|discord[_-]?token|slack[_-]?token|stripe[_-]?key|password|passwd)[""']?\s*[:=]\s*[""']?([^\s""',;}{]{8,})[""']?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex NamedSecretAssignmentRegex();

    [GeneratedRegex(@"(?<!\d)(?:4\d{3}|5[1-5]\d{2}|2(?:22[1-9]|2[3-9]\d|[3-6]\d{2}|7[01]\d|720)|3[47]\d{2}|6(?:011|5\d{2}))(?:[ -]?\d{4}){2,3}(?:[ -]?\d{1,3})?(?!\d)", RegexOptions.CultureInvariant, 50)]
    private static partial Regex PaymentCardRegex();

    [GeneratedRegex(@"\b[5KL][1-9A-HJ-NP-Za-km-z]{50,51}\b", RegexOptions.CultureInvariant, 50)]
    private static partial Regex BitcoinWifKeyRegex();

    [GeneratedRegex(@"(?:private[_ -]?key|wallet[_ -]?key|eth[_ -]?key|seed|mnemonic|приватный\s+ключ)[^\r\n]{0,40}\b(0x[0-9a-fA-F]{64})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 50)]
    private static partial Regex HexCryptoPrivateKeyRegex();
}
