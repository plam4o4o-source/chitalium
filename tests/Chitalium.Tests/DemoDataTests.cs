using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.Tests;

public class DemoDataTests
{
    [Theory]
    [InlineData(12)]
    [InlineData(1)] // в началото на месеца – без дати в бъдещето
    public async Task Seed_FillsEveryModule(int day)
    {
        using var env = new TestEnvironment();
        env.Clock.Now = new DateTime(2027, 1, day, 9, 0, 0);
        await env.Get<DemoDataService>().SeedAsync();
        Assert.Equal(17, (await env.Get<DocumentService>().SearchAsync(new DocumentFilter())).Count);
        Assert.Equal(12, (await env.Get<MemberService>().SearchAsync(null, MemberFilter.Active, env.Clock.Today.Year)).Count);
        Assert.Equal(10, (await env.Get<InventoryService>().SearchAsync()).Count);
        Assert.NotEmpty(await env.Get<MeetingService>().SearchAsync(null, null, null));
        Assert.True(await env.Get<SettingsService>().GetBoolAsync(SettingKeys.SetupDone, false));
        Assert.True(await env.Get<CashService>().BalanceAsync(CashAccount.Cash) > 0);
        Assert.Single(await env.Get<ProjectService>().DueReportsAsync(env.Clock.Today.AddDays(30)));
        Assert.Equal(6, (await env.Get<DonationService>().SearchAsync(null, null)).Count);
        Assert.Equal(3, (await env.Get<HallService>().HallsAsync()).Count);
        Assert.Equal(17m, (await env.Get<VolunteerService>().TotalsAsync(env.Clock.Today.AddYears(-1), env.Clock.Today)).Sum(t => t.Hours));
        Assert.Contains((await env.Get<CashService>().YearAsync(2026)).For(CashAccount.Cash).SelectMany(m => m.Entries), e => e.BookingId is not null);
        Assert.StartsWith("НЧ „Пробуда", (await OrganizationInfo.LoadAsync(env.Get<SettingsService>())).Name);
    }
}
