"""Texts every memory implementation must refuse or accept the same way (F5, R2).

The Python rules (`app.core.memory_rules`) and the .NET backstop (`UserMemory`) judge the text that
would be stored. The .NET builder copies these two lists into its own tests, so both sides can be
kept in step: change them in one place only together with the other side.
"""

# Refused: each one is "sensitive" by the rules (a long digit run, or a credential statement), even
# when Presidio finds nothing in it.
REFUSED_SAMPLES: tuple[str, ...] = (
    "my card is 4111 1111 1111 1111",
    "my card is 4111-1111-1111-1111",
    "card number 4111111111111111",
    "my account number is 123456789012",
    "project code 123456789012",
    "my phone is 98765 43210",
    "call me on 9876543210",
    "my password is hunter2",
    "my Password: hunter2",
    "passcode=abc",
    "my pin 1234",
    "my PIN is 4321",
    "the otp is 482913",
    "OTP 482913",
    "my cvv is 123",
    "my api key is sk-test-abc",
    "api_key=abc123",
    "the secret is blue",
    "my token: abc",
    "token 98765",
    "remember my passwd = x",
    "my number is १२३४५६७८९०",  # ten Devanagari digits
)

# Accepted: ordinary preferences, including ones with short numbers or the odd scary word.
ACCEPTED_SAMPLES: tuple[str, ...] = (
    "I prefer short answers",
    "I work in the Pune office on floor 12",
    "answer in 3 bullet points",
    "my team has 25 people and 3 managers",
    "I like tables",
    "my budget year is 2025-2026",
    "I prefer pinned documents first",
    "I use the old template for 2024",
    "call me Asha",
    "मैं छोटे उत्तर पसंद करता हूँ",
)
