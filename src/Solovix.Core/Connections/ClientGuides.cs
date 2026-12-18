namespace Solovix.Core.Connections;

/// <summary>Which address a guide tool needs.</summary>
public enum GuideAddress
{
    /// <summary>http://127.0.0.1:PORT/v1</summary>
    OpenAi,

    /// <summary>Only a port: the pinned Ollama port (the tool speaks Ollama's own API).</summary>
    OllamaPort
}

/// <summary>A tool that is connected by hand: short steps, then the values to paste (URL, key, model).</summary>
public sealed record ClientGuide(string Id, string Name, GuideAddress Address, string[] StepsTr, string[] StepsEn, string? NoteTr = null, string? NoteEn = null);

/// <summary>Tools whose settings Solovix does not edit (databases, IDE settings stores, web UIs).</summary>
public static class ClientGuides
{
    public const string ApiKey = "solovix";
    public const string ModelFormatTr = "<model> (<motor>)";
    public const string ModelFormatEn = "<model> (<engine>)";

    public static IReadOnlyList<ClientGuide> All { get; } =
    [
        new("cline", "Cline", GuideAddress.OpenAi,
            ["Cline panelinde ayarları (dişli) açın.", "API Provider: OpenAI Compatible.", "Base URL, API Key ve Model ID alanlarına Solovix değerlerini girin."],
            ["Open Cline's settings (gear icon).", "API Provider: OpenAI Compatible.", "Fill in Base URL, API Key and Model ID with the Solovix values."]),
        new("roo", "Roo Code", GuideAddress.OpenAi,
            ["Roo Code ayarlarını açın.", "API Provider: OpenAI Compatible.", "Base URL, API Key ve Model alanlarına Solovix değerlerini girin."],
            ["Open Roo Code's settings.", "API Provider: OpenAI Compatible.", "Fill in Base URL, API Key and Model with the Solovix values."],
            "Roo Code modelin araç çağırmayı desteklemesini ister.", "Roo Code needs a model with native tool calling."),
        new("jetbrains", "JetBrains AI Assistant", GuideAddress.OpenAi,
            ["Settings | Tools | AI Assistant | Providers & API keys.", "Third-party AI providers: OpenAI-compatible; URL ve API Key girin.", "Test Connection, sonra Apply.", "Models Assignment'ta modeli özelliklere atayın."],
            ["Settings | Tools | AI Assistant | Providers & API keys.", "Third-party AI providers: OpenAI-compatible; enter URL and API Key.", "Test Connection, then Apply.", "Assign the model under Models Assignment."],
            "Atanmayan modeller yalnızca AI Chat'te görünür.", "Models that are not assigned show up only in AI Chat."),
        new("android-studio", "Android Studio (Gemini)", GuideAddress.OllamaPort,
            ["Settings > Tools > AI > Model Providers.", "+ ile Local Provider ekleyin; açıklama: Solovix.", "Port: sabitlenmiş Ollama portu.", "Modeli etkinleştirip Agent penceresinde seçin."],
            ["Settings > Tools > AI > Model Providers.", "Add a Local Provider with +; description: Solovix.", "Port: the pinned Ollama port.", "Enable the model and pick it in the Agent window."],
            "Android Studio yalnızca port sorar ve Ollama API'si konuşur; Motorlar sayfasında Ollama için bir sabit port ekleyin.",
            "Android Studio asks only for a port and speaks the Ollama API; add a pinned port for Ollama on the Engines page."),
        new("open-webui", "Open WebUI", GuideAddress.OpenAi,
            ["Admin Panel > Settings > Connections.", "OpenAI API bölümünde + ile bağlantı ekleyin.", "URL ve Key girin, kaydedin."],
            ["Admin Panel > Settings > Connections.", "Add a connection with + under OpenAI API.", "Enter URL and Key, then save."],
            "Docker içinde 127.0.0.1 yerine host.docker.internal yazın.", "In Docker, use host.docker.internal instead of 127.0.0.1."),
        new("zed", "Zed", GuideAddress.OpenAi,
            ["Komut paletinde: agent: open settings.", "LLM Providers > Add Provider.", "API URL, model ID ve bağlam boyutunu girin; API key olarak solovix yazın."],
            ["Command palette: agent: open settings.", "LLM Providers > Add Provider.", "Enter API URL, model ID and context window; use solovix as the API key."]),
        new("cursor", "Cursor", GuideAddress.OpenAi,
            ["Cursor Settings > Models.", "OpenAI API Key: solovix; Override OpenAI Base URL: Solovix URL'si.", $"Modeli kimliğiyle ekleyin: {ModelFormatTr}."],
            ["Cursor Settings > Models.", "OpenAI API Key: solovix; Override OpenAI Base URL: the Solovix URL.", $"Add the model by id: {ModelFormatEn}."],
            "Cursor istekleri kendi sunucularından geçirebilir; 127.0.0.1 erişilemezse bu yol çalışmaz.",
            "Cursor may send requests through its own servers; then 127.0.0.1 is not reachable and this does not work."),
        new("vscodium", "VSCodium", GuideAddress.OpenAi,
            ["Continue ya da Cline uzantısını kurun.", "Cline için yukarıdaki adımları izleyin."],
            ["Install the Continue or Cline extension.", "For Cline, follow the steps above."])
    ];
}
