using AntiDbt.Providers;

namespace AntiDbt.Desktop;

internal static class SettingsProviderText
{
    private static string Pick(string zh, string en, string ja) => UiText.CurrentLanguage switch
    {
        "en" => en,
        "ja" => ja,
        _ => zh
    };

    internal static string ProviderName(ProviderDescriptor provider) => provider.Id switch
    {
        "VolcengineAsr2" => Pick(provider.DisplayName, "Volcengine ASR 2.0", "Volcengine ASR 2.0"),
        "SherpaOnnx" => Pick(provider.DisplayName, "Local streaming recognition (sherpa-onnx)", "ローカルストリーミング認識 (sherpa-onnx)"),
        "HybridStreamingAsr" => Pick(provider.DisplayName, "Hybrid recognition (experimental)", "ハイブリッド認識（実験的）"),
        "AzureSpeech" => Pick(provider.DisplayName, "Azure Speech", "Azure Speech"),
        "VolcengineMachineTranslation" => Pick(provider.DisplayName, "Doubao Machine Translation", "Doubao 機械翻訳"),
        "AzureTranslator" => Pick(provider.DisplayName, "Microsoft Translator (Azure)", "Microsoft Translator (Azure)"),
        "OpenAiCompatible" => Pick(provider.DisplayName, "OpenAI-compatible (multiple services)", "OpenAI 互換（複数サービス）"),
        "BaiduTranslate" => Pick(provider.DisplayName, "Baidu Translate API", "Baidu 翻訳 API"),
        "AliyunMT" => Pick(provider.DisplayName, "Alibaba Cloud Machine Translation", "Alibaba Cloud 機械翻訳"),
        _ => provider.DisplayName
    };

    internal static string CapabilityNote(ProviderDescriptor provider) => provider.Id switch
    {
        "VolcengineAsr2" => Pick(provider.Capability, "Native streaming; Partial + Final; public protocol.", "ネイティブストリーミング、Partial + Final、公開プロトコル。"),
        "SherpaOnnx" => Pick(provider.Capability, "Local offline model inference; native streaming Partial + Final; no cloud API key or network requests required.", "ローカルのオフラインモデル推論。ネイティブストリーミング Partial + Final。クラウド API キーとネットワーク通信は不要です。"),
        "HybridStreamingAsr" => Pick(provider.Capability, "Local live streaming preview (sherpa-onnx) plus high-accuracy cloud sentence finals (Groq Whisper); combines millisecond-scale display latency with high accuracy.", "ローカルのリアルタイムプレビュー (sherpa-onnx) とクラウドの高精度な文単位の確定結果 (Groq Whisper) を組み合わせ、ミリ秒単位の表示と高精度を両立します。"),
        "GroqWhisper" => Pick(provider.Capability, "Transcribes segments split by local energy VAD; Final only, no native Partial. Each request is billed for at least 10 seconds; short segments may increase costs.", "ローカルのエネルギー VAD で分割して書き起こします。Final のみでネイティブ Partial はありません。リクエストごとに最低 10 秒分が課金され、短い分割は料金を増やす場合があります。"),
        "AzureSpeech" => Pick(provider.Capability, "Continuous recognition with the official Speech SDK; Partial + Final.", "公式 Speech SDK による連続認識。Partial + Final。"),
        "GoogleCloudSpeech" => Pick(provider.Capability, "Official V2 gRPC StreamingRecognize; Partial + Final; proactively reconnects after about 4 minutes 45 seconds.", "公式 V2 gRPC StreamingRecognize。Partial + Final。約 4 分 45 秒で自動的に再接続します。"),
        "VolcengineMachineTranslation" => Pick(provider.Capability, "HTTP translation of complete segments; the public API has no context field.", "HTTP による完全なセグメントの翻訳。公開 API にはコンテキストフィールドがありません。"),
        "DeepL" => Pick(provider.Capability, "Official Free/Pro API; supports short context; does not use website translation.", "公式 Free/Pro API。短いコンテキストに対応し、Web サイトの翻訳機能は使用しません。"),
        "AzureTranslator" => Pick(provider.Capability, "Official Azure text translation; set the region according to the resource type.", "公式 Azure テキスト翻訳。リソースの種類に応じてリージョンを設定します。"),
        "GoogleTranslationBasic" => Pick(provider.Capability, "V2 API key authentication, independent of Speech service-account authentication.", "V2 API キー認証。Speech のサービスアカウント認証とは独立しています。"),
        "GroqLlm" or "OpenAiCompatible" => Pick(provider.Capability, "Chat Completions text translation; confirm language support for the selected model.", "Chat Completions によるテキスト翻訳。選択したモデルの対応言語を確認してください。"),
        "BaiduTranslate" => Pick(provider.Capability, "General text translation; some languages require advanced account entitlements.", "汎用テキスト翻訳。一部の言語にはアカウントの上位権限が必要です。"),
        "AliyunMT" => Pick(provider.Capability, "Official SDK TranslateGeneral; in-flight calls may continue to incur charges after waiting is canceled.", "公式 SDK TranslateGeneral。待機をキャンセルしても、実行中の呼び出しは課金される場合があります。"),
        _ => provider.Capability
    };

    internal static string PresetName(ApiPreset preset) => preset.Id switch
    {
        "SiliconFlow" => Pick(preset.Name, "SiliconFlow", "SiliconFlow"),
        "TencentTokenHub" => Pick(preset.Name, "Tencent TokenHub (Guangzhou)", "Tencent TokenHub（広州）"),
        "TencentTokenHubIntl" => Pick(preset.Name, "Tencent TokenHub (Singapore)", "Tencent TokenHub（シンガポール）"),
        "Other" => Pick(preset.Name, "Other / self-hosted", "その他 / セルフホスト"),
        _ => preset.Name
    };

    internal static string FieldLabel(ProviderField field, string providerId)
    {
        if (UiText.CurrentLanguage is not ("en" or "ja")) return field.Label;
        string Label(string en, string ja) => Pick(field.Label, en, ja);
        return field.Key switch
        {
            "Endpoint" => providerId switch
            {
                "VolcengineAsr2" => Label("WebSocket URL", "WebSocket URL"),
                "GroqWhisper" => Label("Transcription URL", "書き起こし URL"),
                "DeepL" => Label("API Free / Pro URL", "API Free / Pro URL"),
                "GoogleTranslationBasic" => Label("Basic V2 URL", "Basic V2 URL"),
                "GroqLlm" or "OpenAiCompatible" => Label("Base URL (HTTPS; automatic redirects prohibited)", "Base URL（HTTPS、自動リダイレクト禁止）"),
                "AliyunMT" => Label("Official regional endpoint", "公式リージョンエンドポイント"),
                _ => Label("HTTPS endpoint", "HTTPS エンドポイント")
            },
            "ApiKey" => providerId switch
            {
                "HybridStreamingAsr" => Label("Groq API key (cloud Final; leave blank for local-only finals)", "Groq API キー（クラウド Final 用。空欄ならローカルのみで確定）"),
                "GroqWhisper" => Label("Groq API key", "Groq API キー"),
                "AzureSpeech" => Label("Speech key", "Speech キー"),
                "DeepL" => Label("DeepL API key", "DeepL API キー"),
                "AzureTranslator" => Label("Translator key", "Translator キー"),
                "GoogleTranslationBasic" => Label("Restricted Google API key", "制限付き Google API キー"),
                "BaiduTranslate" => Label("Secret key", "シークレットキー"),
                "AliyunMT" => Label("AccessKey Secret", "AccessKey Secret"),
                _ => Label("API key", "API キー")
            },
            "Model" => providerId switch
            {
                "SherpaOnnx" => Label("Model directory path", "モデルディレクトリのパス"),
                "HybridStreamingAsr" => Label("Local model directory path", "ローカルモデルディレクトリのパス"),
                "GroqWhisper" => Label("Whisper model", "Whisper モデル"),
                "GroqLlm" or "OpenAiCompatible" => Label("Text model ID (enter manually or fetch explicitly)", "テキストモデル ID（手動入力または明示的に取得）"),
                _ => Label("Recognition model", "認識モデル")
            },
            "Language" => providerId switch
            {
                "VolcengineAsr2" => Label("Language (blank: service default)", "言語（空欄：サービスの既定値）"),
                "SherpaOnnx" or "HybridStreamingAsr" => Label("Recognition language (blank: auto / model default)", "認識言語（空欄：自動 / モデルの既定値）"),
                "GroqWhisper" => Label("Source language ISO code (blank: auto)", "原言語の ISO コード（空欄：自動）"),
                _ => Label("BCP-47 language", "BCP-47 言語")
            },
            "resourceId" => Label("Resource ID", "リソース ID"),
            "appId" => providerId == "BaiduTranslate" ? Label("APPID", "APPID") : Label("Legacy APP ID", "旧方式の APP ID"),
            "accessKey" => Label("Legacy access token", "旧方式のアクセストークン"),
            "numThreads" => providerId == "HybridStreamingAsr" ? Label("Local inference threads", "ローカル推論スレッド数") : Label("Inference threads", "推論スレッド数"),
            "decodingMethod" => Label("Decoding method", "デコード方式"),
            "rule1TrailingSilence" => Label("Long-pause silence threshold (s)", "長いポーズの無音しきい値（秒）"),
            "rule2TrailingSilence" => Label("Native short-pause silence (s)", "ネイティブの短いポーズの無音時間（秒）"),
            "rule3UtteranceLength" => Label("Native maximum utterance length (s)", "ネイティブの最大発話長（秒）"),
            "sentenceSilenceMs" => Label("Sentence boundary silence (ms)", "文分割の無音時間（ミリ秒）"),
            "sentencePreferredSeconds" => Label("Preferred sentence duration (s)", "推奨する文の長さ（秒）"),
            "sentenceMaxSeconds" => Label("Maximum continuous segment (s)", "連続セグメントの最大長（秒）"),
            "sentenceMaxChars" => Label("Preferred English character count", "推奨する英語の文字数"),
            "sentenceStabilityMs" => Label("Boundary stability time (ms)", "境界の安定時間（ミリ秒）"),
            "sentenceVadThreshold" => Label("Sentence segmentation energy threshold", "文分割のエネルギーしきい値"),
            "enableSemanticBoundaries" => Label("Enable semantic phrase boundaries (experimental)", "意味に基づくフレーズ分割を有効化（実験的）"),
            "sentenceSemanticExtensionMs" => Label("Extra wait for semantic pauses (ms)", "意味的なポーズの追加待機時間（ミリ秒）"),
            "enableAdaptiveEnergy" => Label("Enable adaptive energy detection (experimental)", "適応型エネルギー検出を有効化（実験的）"),
            "cloudEndpoint" => Label("Cloud Whisper endpoint", "クラウド Whisper エンドポイント"),
            "cloudModel" => Label("Cloud Whisper model", "クラウド Whisper モデル"),
            "cloudTimeoutSeconds" => Label("Cloud final timeout (s)", "クラウド確定結果のタイムアウト（秒）"),
            "minSegmentMs" => Label("Minimum segment length (ms)", "最小セグメント長（ミリ秒）"),
            "maxSegmentMs" => Label("Maximum segment length (ms)", "最大セグメント長（ミリ秒）"),
            "silenceMs" => Label("Silence split duration (ms)", "無音による分割時間（ミリ秒）"),
            "overlapMs" => Label("Forced-split overlap (ms)", "強制分割時の重複時間（ミリ秒）"),
            "vadThreshold" => Label("Energy threshold (not semantic VAD)", "エネルギーしきい値（意味的 VAD ではありません）"),
            "timeoutSeconds" => Label("Request timeout (s)", "リクエストのタイムアウト（秒）"),
            "region" => providerId switch
            {
                "AzureTranslator" => Label("Region (required if the resource needs it)", "リージョン（リソースで必要な場合は必須）"),
                "AzureSpeech" => Label("Azure region", "Azure リージョン"),
                _ => Label("Region", "リージョン")
            },
            "project" => Label("Google Cloud project ID", "Google Cloud プロジェクト ID"),
            "serviceAccountJson" => Label("Service-account JSON (encrypted; no environment credentials)", "サービスアカウント JSON（暗号化。環境の認証情報は読み取りません）"),
            "modelLanguages" => Label("Confirmed model languages (comma-separated, e.g. zh-Hans,en,ja)", "確認済みのモデル対応言語（カンマ区切り、例：zh-Hans,en,ja）"),
            "temperature" => Label("Temperature", "温度"),
            "sendTemperature" => Label("Send temperature parameter", "温度パラメーターを送信"),
            "maxTokens" => Label("Maximum output tokens", "最大出力トークン数"),
            "tokenLimitParameter" => Label("Token limit parameter", "トークン上限パラメーター"),
            "allowLocalHttp" => Label("Explicitly allow local HTTP test endpoints", "ローカル HTTP テストエンドポイントを明示的に許可"),
            "prompt" => Label("Optional prompt; supports {target}/{source}", "任意のプロンプト。{target}/{source} に対応"),
            "extendedLanguages" => Label("Advanced language entitlement confirmed", "上位言語権限が有効であることを確認済み"),
            "accessKeyId" => Label("AccessKey ID (stored encrypted)", "AccessKey ID（暗号化して保存）"),
            _ => field.Label
        };
    }

    internal static string GuideNote(ProviderDescriptor provider)
    {
        var zh = ServiceGuides.For(provider.Id).Note;
        return provider.Id switch
        {
            "BaiduTranslate" => Pick(zh, "APPID + secret key; confirm advanced-language entitlements. Free allowances depend on your account.", "APPID とシークレットキーを使用します。上位言語の権限を確認してください。無料枠はアカウントによって異なります。"),
            "AliyunMT" => Pick(zh, "AccessKey ID and Secret are both encrypted; in-flight SDK requests may still complete.", "AccessKey ID と Secret は両方とも暗号化されます。実行中の SDK リクエストはそのまま完了する場合があります。"),
            "SherpaOnnx" or "HybridStreamingAsr" => Pick(zh, "Local offline sherpa-onnx model inference has no API charges; hybrid mode can optionally use Groq Whisper for sentence finals.", "ローカルのオフライン sherpa-onnx 推論に API 料金はかかりません。ハイブリッドモードでは任意で Groq Whisper を使い、文単位の確定結果を生成できます。"),
            "DeepL" => Pick(zh, "Choose Free or Pro; other translation services do not need a DeepL key.", "Free または Pro を選択できます。他の翻訳サービスに DeepL キーは不要です。"),
            "GroqWhisper" or "GroqLlm" => Pick(zh, "Whisper produces segmented Final-only results; text-model language support depends on the selected model.", "Whisper は分割された Final のみを生成します。テキストモデルの対応言語は選択したモデルによって異なります。"),
            "AzureSpeech" or "AzureTranslator" => Pick(zh, "Speech and Translator resources and keys are separate; the region must match the resource.", "Speech と Translator のリソースおよびキーは別々です。リージョンはリソースと一致する必要があります。"),
            "GoogleCloudSpeech" or "GoogleTranslationBasic" => Pick(zh, "Speech uses an explicitly supplied service account; Translation Basic uses a separate restricted API key.", "Speech は明示的に指定したサービスアカウントを使用します。Translation Basic は独立した制限付き API キーを使用します。"),
            "VolcengineAsr2" or "VolcengineMachineTranslation" => Pick(zh, "Current Volcengine async supports only mixed Chinese/English mode; LiveInterpret remains an unverified optional feature.", "現在の Volcengine async は中国語・英語の混合モードのみ対応しています。LiveInterpret は未検証のオプションです。"),
            _ => Pick(zh, "API compatibility does not guarantee multilingual model quality; confirm the selected service's models and billing.", "API 互換性はモデルの多言語品質を保証しません。選択したサービスのモデルと料金を確認してください。")
        };
    }
}
