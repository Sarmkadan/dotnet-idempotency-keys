namespace DotnetIdempotencyKeys.Tests;

public class OptionsValidationTests
{
    public static TheoryData<string, string> InvalidHeaderNames()
    {
        var data = new TheoryData<string, string>();
        foreach (var property in new[] { nameof(IdempotencyOptions.HeaderName), nameof(IdempotencyOptions.ReplayedHeaderName) })
        {
            foreach (var value in new[] { "", " ", "Idempotency Key", "X:Y", "Ключ" })
            {
                data.Add(property, value);
            }
        }

        return data;
    }

    public static TheoryData<TimeSpan, bool> CleanupIntervals() => new()
    {
        { TimeSpan.Zero, true },
        { TimeSpan.FromTicks(1), false },
        { TimeSpan.FromMilliseconds(1), true },
        { TimeSpan.FromDays(49), true },
        { TimeSpan.FromDays(60), false },
        { TimeSpan.FromSeconds(-1), false },
    };

    [Fact]
    public void Defaults_AreValid()
    {
        var options = new IdempotencyOptions();

        options.Validate();
    }

    [Theory]
    [MemberData(nameof(InvalidHeaderNames))]
    public void InvalidHeaderNames_Throw(string property, string value)
    {
        var options = new IdempotencyOptions();
        if (property == nameof(IdempotencyOptions.HeaderName))
        {
            options.HeaderName = value;
        }
        else
        {
            options.ReplayedHeaderName = value;
        }

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);

        Assert.Contains(property, ex.Message);
    }

    [Fact]
    public void Ttl_MaxValue_Throws()
    {
        var options = new IdempotencyOptions { Ttl = TimeSpan.MaxValue };

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);

        Assert.Contains("Ttl", ex.Message);
    }

    [Fact]
    public void Ttl_TenYears_IsValid()
    {
        var options = new IdempotencyOptions { Ttl = TimeSpan.FromDays(3650) };

        options.Validate();
    }

    [Fact]
    public void InFlightTimeout_Zero_Throws()
    {
        var options = new IdempotencyOptions { InFlightTimeout = TimeSpan.Zero };

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);

        Assert.Contains("InFlightTimeout", ex.Message);
    }

    [Theory]
    [MemberData(nameof(CleanupIntervals))]
    public void CleanupInterval_Boundaries(TimeSpan interval, bool valid)
    {
        var options = new IdempotencyOptions { CleanupInterval = interval };

        if (valid)
        {
            options.Validate();
        }
        else
        {
            var ex = Assert.Throws<InvalidOperationException>(options.Validate);
            Assert.Contains("CleanupInterval", ex.Message);
        }
    }

    [Fact]
    public void Methods_Empty_Throws()
    {
        var options = new IdempotencyOptions();
        options.Methods.Clear();

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);

        Assert.Contains("Methods", ex.Message);
    }

    [Fact]
    public void MaxKeyLength_Zero_Throws_WithMessageNamingMaxKeyLength()
    {
        var options = new IdempotencyOptions { MaxKeyLength = 0 };

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);

        Assert.Contains("MaxKeyLength", ex.Message);
    }

    [Fact]
    public void MaxResponseBodyBytes_Zero_IsValid()
    {
        var options = new IdempotencyOptions { MaxResponseBodyBytes = 0 };

        options.Validate();
    }
}
