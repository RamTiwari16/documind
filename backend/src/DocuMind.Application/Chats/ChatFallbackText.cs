namespace DocuMind.Application.Chats;

/// <summary>
/// The fixed text stored as the assistant message when the answer that was streamed must not be kept (the AI service broke off,
/// the output was blocked, a citation was not allowed). It is never model output, so it is safe to store and to show again.
/// </summary>
public static class ChatFallbackText
{
    /// <summary>The answer could not be given from the user's documents.</summary>
    public static string NotAnswered(string language) => language == "hi"
        ? "मैं आपके दस्तावेज़ों के आधार पर इसका उत्तर नहीं दे सकता।"
        : "I could not provide an answer to this from your documents.";

    /// <summary>The answer service failed or was too slow.</summary>
    public static string Unavailable(string language) => language == "hi"
        ? "अभी उत्तर देना संभव नहीं है। कृपया थोड़ी देर बाद फिर कोशिश करें।"
        : "I could not answer this right now. Please try again in a moment.";
}
