namespace AgentTracker;

/// <summary>Made-up chats for screenshots, so nobody has to publish their own.</summary>
public static class Demo
{
    public static LimitsView Limits => new(LimitState.Ok, DateTime.UtcNow,
        [new("5-hour limit", 46, DateTime.UtcNow.AddMinutes(133)), new("Weekly limit", 28, DateTime.UtcNow.AddHours(76))]);

    public static IReadOnlyList<ProviderUsage> Used =>
    [
        new(Provider.Claude, new(2026, 3, 9), new(251_000, 77_900, 5_690_000), new(2_140_000, 688_000, 61_000_000), new(9_300_000, 2_900_000, 274_000_000),
            new(48_200_000, 14_600_000, 1_420_000_000), [new("claude-opus-5-6", new(31_000_000, 9_800_000, 960_000_000)),
            new("claude-sonnet-5-6", new(14_900_000, 4_300_000, 410_000_000)), new("claude-haiku-5-5", new(2_300_000, 500_000, 50_000_000))]),
        new(Provider.Codex, new(2026, 6, 2), new(61_000, 12_000, 1_400_000), new(840_000, 190_000, 22_000_000), new(3_100_000, 720_000, 88_000_000),
            new(11_400_000, 2_700_000, 310_000_000), [new("gpt-6.2-sol", new(8_300_000, 2_000_000, 226_000_000)), new("gpt-5.6-sol", new(3_100_000, 700_000, 84_000_000))])
    ];

    public static Snapshot Chats
    {
        get
        {
            static TimeSpan S(int s) => TimeSpan.FromSeconds(s);
            static StepView Done(string t, int s, int k) => new(t, StepStatus.Done, S(s), new(k * 700, k * 300, k * 9000), 1);
            static StepView Next(string t) => new(t, StepStatus.Pending, null, default, 0);
            var now = DateTime.Now;
            return new(
            [
                new("1", "Checkout rewrite", "storefront", "claude-opus-5-6", 124_000, RunState.Working, now,
                [
                    new("1a", "Move checkout to the new payments API and keep saved cards working", RunState.Working, 57, S(400), S(552),
                        new(96_000, 41_000, 2_900_000), now.AddSeconds(-552), "Run the checkout tests",
                    [
                        Done("Read the current checkout flow", 74, 18), Done("Add the payments client", 161, 39), Done("Migrate saved cards", 203, 52),
                        new("Update and run the tests", StepStatus.Active, S(114), new(20_000, 8_000, 700_000), 0.42),
                        Next("Try a purchase in the browser"), Next("Write the migration notes")
                    ]),
                    new("1b", "How are saved cards stored today?", RunState.Done, 100, null, S(38), new(21_000, 1_400, 180_000), now.AddMinutes(-14), null, [])
                ]),
                new("5", "Inventory import", "warehouse", "gpt-6.2-sol", 72_000, RunState.Working, now,
                [
                    new("5a", "Import the supplier spreadsheet and flag rows that don't match", RunState.Working, 38, S(260), S(187),
                        new(61_000, 12_000, 1_400_000), now.AddSeconds(-187), "Running a command",
                    [
                        Done("Read the spreadsheet format", 58, 16), new("Write the importer", StepStatus.Active, S(129), new(31_000, 8_000, 800_000), 0.5),
                        Next("Check it against last month")
                    ])
                ], Provider.Codex),
                new("2", "Slow search page", "docs-site", "claude-sonnet-5-6", 61_000, RunState.NeedsYou, now,
                [
                    new("2a", "Search takes four seconds on mobile, find out why and fix it", RunState.NeedsYou, 50, null, S(171),
                        new(38_000, 9_500, 610_000), now.AddMinutes(-6), "Asking you a question",
                    [
                        Done("Profile a search on a slow phone", 96, 26),
                        new("Choose how to split the index", StepStatus.Active, S(75), new(12_000, 3_000, 240_000), 0.5)
                    ])
                ]),
                new("3", "Release 2.4", "storefront", "claude-opus-5-6", 88_000, RunState.Done, now.AddHours(-1),
                [
                    new("3a", "Write the 2.4 changelog and tag the release", RunState.Done, 100, null, S(208), new(44_000, 12_000, 900_000), now.AddHours(-1), null,
                        [Done("Collect merged changes", 61, 15), Done("Write the changelog", 98, 29), Done("Tag and publish", 49, 12)])
                ]),
                new("4", "Flaky login test", "mobile-app", "claude-haiku-5-5", 35_000, RunState.Stopped, now.AddHours(-3),
                [
                    new("4a", "Fix the login test that fails about one time in ten", RunState.Stopped, 66, null, S(312), new(52_000, 14_000, 1_100_000), now.AddHours(-3), null,
                        [Done("Reproduce the failure", 188, 40), Done("Wait for the session to load", 124, 26), Next("Run it 200 times")])
                ])
            ], [], new(LimitState.Ok, DateTime.UtcNow, [new("5-hour limit", 12, DateTime.UtcNow.AddMinutes(201)), new("Weekly limit", 63, DateTime.UtcNow.AddHours(51))]));
        }
    }
}
