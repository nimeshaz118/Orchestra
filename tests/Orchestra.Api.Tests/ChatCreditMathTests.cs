using Orchestra.Api.Models.Entities;
using Orchestra.Api.Modules.Conversations;
using Xunit;

namespace Orchestra.Api.Tests;

public sealed class ChatCreditMathTests
{
    [Fact]
    public void Uses_model_pricing_and_configured_usd_conversion()
    {
        var price = new ModelPricing
        {
            InputCostPerMillionTokens = 2m,
            OutputCostPerMillionTokens = 4m
        };
        var usd = ChatCredits.Cost(1_000, 1_000, price);
        Assert.Equal(0.006m, usd);
        Assert.Equal(0.6m, ChatCredits.Credits(usd, 100m));
        Assert.Equal(100m, ChatCredits.Credits(1m, 100m));
    }

    [Fact]
    public void Rounds_tiny_charges_up_to_eight_decimal_places()
    {
        Assert.Equal(0.00000001m, ChatCredits.Credits(0.000000000001m, 100m));
        Assert.Equal(0m, ChatCredits.Credits(0m, 1_000m));
    }
}
