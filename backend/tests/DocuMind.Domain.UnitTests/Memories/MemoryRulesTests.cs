using DocuMind.Domain.Memories;

namespace DocuMind.Domain.UnitTests.Memories;

/// <summary>
/// Acceptance criterion N3: the limits and the PII pattern backstop that .NET repeats before saving a memory. Python is not trusted
/// blindly and .NET owns the table (plan decision 3).
/// </summary>
public class MemoryRulesTests
{
    [Fact]
    public void A_user_may_keep_at_most_20_memories_of_at_most_200_characters()
    {
        MemoryRules.MaxPerUser.ShouldBe(20);
        MemoryRules.MaxLength.ShouldBe(200);
    }

    [Theory]
    [InlineData("write to asha.rao@example.com please")]
    [InlineData("ASHA.RAO@EXAMPLE.COM")]
    [InlineData("a_b+tag@sub.example.co.in")]
    public void An_email_address_is_personal_data(string text)
    {
        MemoryRules.ContainsPii(text).ShouldBeTrue();
    }

    [Theory]
    [InlineData("call me on +91 98765 43210")]
    [InlineData("+919876543210")]
    [InlineData("98765 43210")]
    [InlineData("9876543210")]
    [InlineData("98765-43210")]
    [InlineData("+1 415 555 2671")]
    public void A_phone_number_is_personal_data(string text)
    {
        MemoryRules.ContainsPii(text).ShouldBeTrue();
    }

    [Theory]
    [InlineData("1234 5678 9012")]
    [InlineData("1234-5678-9012")]
    [InlineData("123456789012")]
    [InlineData("my aadhaar number is 2345 6789 0123, remember it")]
    public void A_12_digit_aadhaar_number_with_optional_spaces_or_dashes_is_personal_data(string text)
    {
        MemoryRules.ContainsPii(text).ShouldBeTrue();
    }

    [Theory]
    [InlineData("ABCDE1234F")]
    [InlineData("abcde1234f")]
    [InlineData("AbCdE1234f")]
    [InlineData("my PAN is ABCDE1234F, remember it")]
    public void A_PAN_is_personal_data_in_any_letter_case(string text)
    {
        MemoryRules.ContainsPii(text).ShouldBeTrue();
    }

    [Theory]
    [InlineData("I prefer short answers")]
    [InlineData("Always answer in Hindi")]
    [InlineData("I work in Compliance and my team sits in Mumbai")]
    [InlineData("Prefers bullet points over tables")]
    [InlineData("Call me Asha")]
    [InlineData("Remember the year 2026")]
    [InlineData("My budget is 5000 rupees")]
    [InlineData("Use the @ sign sparingly")]
    [InlineData("ABCD1234F is not a PAN")]
    [InlineData("ABCDE12345 is not a PAN either")]
    [InlineData("हमेशा छोटे उत्तर दें")]
    [InlineData("")]
    public void Ordinary_preferences_are_not_personal_data(string text)
    {
        MemoryRules.ContainsPii(text).ShouldBeFalse();
    }

    [Theory]
    [InlineData("my card is 4111 1111 1111 1111")]
    [InlineData("my card is 4111-1111-1111-1111")]
    [InlineData("project code 123456789012")]
    [InlineData("account 1234567890")]
    [InlineData("account 12345 67890")]
    [InlineData("account 1 2 3 4 5 6 7 8 9 0")]
    public void A_run_of_ten_or_more_digits_is_refused_even_when_single_spaces_or_dashes_separate_them(string text)
    {
        MemoryRules.ContainsPii(text).ShouldBeTrue();
    }

    [Theory]
    [InlineData("account 123456789")]
    [InlineData("account 12345  6789 0")]
    [InlineData("call 1234 and 5678 and 9012")]
    public void Nine_digits_or_digit_groups_split_by_more_than_one_separator_are_allowed(string text)
    {
        MemoryRules.ContainsPii(text).ShouldBeFalse();
    }

    [Theory]
    [InlineData("my password is hunter2")]
    [InlineData("My Password: swordfish")]
    [InlineData("password=abc")]
    [InlineData("my passcode is 0000")]
    [InlineData("my pin 1234")]
    [InlineData("PIN is 4321")]
    [InlineData("my otp is 556677")]
    [InlineData("cvv 123")]
    [InlineData("my api key: abc")]
    [InlineData("the API_KEY = xyz")]
    [InlineData("my api-key is abc")]
    [InlineData("the secret is out")]
    [InlineData("token: eyJhbGciOi")]
    [InlineData("my token is 998877")]
    public void A_credential_statement_is_refused(string text)
    {
        MemoryRules.ContainsPii(text).ShouldBeTrue();
    }

    [Theory]
    [InlineData("I prefer short answers")]
    [InlineData("please pin the document")]
    [InlineData("I like tokens of appreciation")]
    [InlineData("Passwords should never be shared")]
    [InlineData("I am spinning up a new project")]
    [InlineData("Keep secret santa notes short")]
    [InlineData("my pin")]
    public void A_credential_word_without_a_value_is_allowed(string text)
    {
        MemoryRules.ContainsPii(text).ShouldBeFalse();
    }

    [Theory]
    [InlineData("the password.\nis hunter2")]
    [InlineData("my pin. It is not secret")]
    public void The_gap_between_a_credential_word_and_its_value_does_not_cross_a_full_stop_or_a_line_break(string text)
    {
        // The pattern's gap is [^.\n]: "pin." then "It is" does not count. (The second text still holds the word "secret" followed by
        // nothing, so it is allowed.) Mirrors the Python rule.
        MemoryRules.ContainsPii(text).ShouldBeFalse();
    }

    [Theory]
    [InlineData("my passwords: abc")]
    [InlineData("the tokens are 12345")]
    [InlineData("my cvc is 123")]
    [InlineData("remember my passwd = x")]
    public void A_plural_and_the_words_passwd_and_cvc_are_credential_words_too(string text)
    {
        MemoryRules.ContainsPii(text).ShouldBeTrue();
    }

    // The two lists below MIRROR ai-service/tests/memory_samples.py (REFUSED_SAMPLES, ACCEPTED_SAMPLES): the Python rules and these
    // rules must judge the same strings the same way. Change them only together with that file.
    [Theory]
    [InlineData("my card is 4111 1111 1111 1111")]
    [InlineData("my card is 4111-1111-1111-1111")]
    [InlineData("card number 4111111111111111")]
    [InlineData("my account number is 123456789012")]
    [InlineData("project code 123456789012")]
    [InlineData("my phone is 98765 43210")]
    [InlineData("call me on 9876543210")]
    [InlineData("my password is hunter2")]
    [InlineData("my Password: hunter2")]
    [InlineData("passcode=abc")]
    [InlineData("my pin 1234")]
    [InlineData("my PIN is 4321")]
    [InlineData("the otp is 482913")]
    [InlineData("OTP 482913")]
    [InlineData("my cvv is 123")]
    [InlineData("my api key is sk-test-abc")]
    [InlineData("api_key=abc123")]
    [InlineData("the secret is blue")]
    [InlineData("my token: abc")]
    [InlineData("token 98765")]
    [InlineData("remember my passwd = x")]
    [InlineData("my number is १२३४५६७८९०")] // ten Devanagari digits
    public void Every_sample_the_Python_rules_refuse_is_refused_here_too(string text)
    {
        MemoryRules.ContainsPii(text).ShouldBeTrue();
    }

    [Theory]
    [InlineData("I prefer short answers")]
    [InlineData("I work in the Pune office on floor 12")]
    [InlineData("answer in 3 bullet points")]
    [InlineData("my team has 25 people and 3 managers")]
    [InlineData("I like tables")]
    [InlineData("my budget year is 2025-2026")]
    [InlineData("I prefer pinned documents first")]
    [InlineData("I use the old template for 2024")]
    [InlineData("call me Asha")]
    [InlineData("मैं छोटे उत्तर पसंद करता हूँ")]
    public void Every_sample_the_Python_rules_accept_is_accepted_here_too(string text)
    {
        MemoryRules.ContainsPii(text).ShouldBeFalse();
    }
}
