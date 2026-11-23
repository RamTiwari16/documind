namespace DocuMind.Api.IntegrationTests.Support;

/// <summary>
/// Text for tests that must pass the memory rules. A GUID in hex is NOT safe there: ten digits in a row look like a phone number
/// and twelve like an Aadhaar number, so a random hex suffix would make a memory fail now and then. Letters only.
/// </summary>
public static class Words
{
    /// <summary>"prefix" followed by ten random lowercase letters: unique per call and never mistaken for personal data.</summary>
    public static string Unique(string prefix)
    {
        var letters = new char[10];
        for (var i = 0; i < letters.Length; i++)
        {
            letters[i] = (char)('a' + Random.Shared.Next(26));
        }

        return $"{prefix} {new string(letters)}";
    }
}
