using HermesProxy.World;
using Xunit;

namespace HermesProxy.Tests.World;

/// <summary>
/// The Alterac Valley battle standards (creatures 14751 and 14752) come from a 1.12 server
/// with displays 14782 and 14783. The 1.14.2 client has a row for each, but the model files
/// those rows name are not in its data, so it drew its missing-model cube. The display hotfix
/// rows give them the models of the generic Horde and Alliance Battle Standard (displays
/// 14542 and 14541), which the client has.
/// </summary>
public class BattleStandardDisplayTests
{
    static BattleStandardDisplayTests() => UnitScaleTestData.EnsureLoaded();

    [Theory]
    [InlineData(14782u, 14542u, 1972u)] // Frostwolf Battle Standard, Horde Battle Standard
    [InlineData(14783u, 14541u, 1971u)] // Stormpike Battle Standard, Alliance Battle Standard
    public void AlteracStandardDrawsWithTheGenericStandardModel(uint alteracDisplay, uint genericDisplay, uint model)
    {
        Assert.Equal(model, UnitScale.ClientModelId(genericDisplay));
        Assert.Equal(model, UnitScale.ClientModelId(alteracDisplay));
    }
}
