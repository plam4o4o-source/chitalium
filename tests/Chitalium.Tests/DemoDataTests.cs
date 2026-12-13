using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.Tests;

public class DemoDataTests
{
    [Fact]
    public async Task Seed_FillsEveryModule()
    {
        using var env = new TestEnvironment();
        await env.Get<DemoDataService>().SeedAsync();
        Assert.Equal(10, (await env.Get<DocumentService>().SearchAsync(new DocumentFilter())).Count);
        Assert.Equal(12, (await env.Get<MemberService>().SearchAsync(null, MemberFilter.Active, env.Clock.Today.Year)).Count);
        Assert.Equal(3, (await env.Get<InventoryService>().SearchAsync()).Count);
        Assert.NotEmpty(await env.Get<MeetingService>().SearchAsync(null, null, null));
        Assert.True(await env.Get<SettingsService>().GetBoolAsync(SettingKeys.SetupDone, false));
        Assert.StartsWith("НЧ „Пробуда", (await OrganizationInfo.LoadAsync(env.Get<SettingsService>())).Name);
    }
}
