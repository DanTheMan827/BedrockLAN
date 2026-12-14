// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Xunit;

namespace BedrockLan.Tests;

public class ProtocolVersionTests
{
    [Theory]
    [InlineData("2026-12-13.1", "2026-12-10.1", 1)]
    [InlineData("2026-12-10.1", "2026-12-13.1", -1)]
    [InlineData("2026-12-13.10", "2026-12-13.9", 1)] // the counter compares as a number
    [InlineData("2026-12-13.2", "2026-12-13.2", 0)]
    [InlineData("2027-01-01.1", "2026-12-31.9", 1)]
    [InlineData("custom-b", "custom-a", 1)] // anything else compares as text
    public void CompareVersions_OrdersByDateThenCounter(string a, string b, int expected)
    {
        Assert.Equal(expected, ProtocolConfig.CompareVersions(a, b));
        Assert.Equal(-expected, ProtocolConfig.CompareVersions(b, a));
    }

    [Fact]
    public void Default_IsNotOlderThanItself()
    {
        Assert.False(ProtocolConfig.Default.IsOlderThanDefault);
    }

    [Fact]
    public void OlderConfig_IsOlderThanDefault()
    {
        var older = ProtocolConfig.DefaultText.Replace(
            $"\"configVersion\": \"{ProtocolConfig.Default.ConfigVersion}\"", "\"configVersion\": \"2000-01-01.1\"");
        Assert.True(ProtocolConfig.TryParse(older, out var config, out var error), error);
        Assert.True(config!.IsOlderThanDefault);
    }
}
