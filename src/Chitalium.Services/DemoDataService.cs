using Chitalium.Core;

namespace Chitalium.Services;

/// <summary>
/// Примерни данни за демонстрационния режим. Използва се САМО в отделна демонстрационна папка
/// (Chitalium.exe --demo) – никога в истинските данни, защото регистрационните номера не могат да се връщат.
/// </summary>
public class DemoDataService(SettingsService settings, ContactService contacts, DocumentService docs, TaskService tasks,
    MemberService members, MeetingService meetings, ActivityService activities, InventoryService inventory, CashService cash,
    ProjectService projects, DonationService donations, HallService halls, VolunteerService volunteers, IClock clock)
{
    public async Task SeedAsync()
    {
        var today = clock.Today;
        var year = today.Year;
        // Дата преди N месеца; в текущия месец – не по-късно от днес (бъдещи дати не се приемат).
        DateTime Day(int monthsAgo, int day)
        {
            var d = new DateTime(today.AddMonths(-monthsAgo).Year, today.AddMonths(-monthsAgo).Month, Math.Min(day, 28));
            return d > today ? today : d;
        }

        await new OrganizationInfo("НЧ „Пробуда – 1905“", "ул. „Христо Ботев“ 12", "с. Примерно", "0888 123 456", "probuda@example.bg",
            "000000000", "Мария Петрова", "Председател").SaveAsync(settings);
        await settings.SetAsync(SettingKeys.SetupDone, true);

        var obshtina = await contacts.SaveAsync(new Contact { Name = "Община Примерно", Type = ContactType.Institution, City = "гр. Примерно", Address = "пл. „Възраждане“ 1", Email = "obshtina@example.bg" });
        var mk = await contacts.SaveAsync(new Contact { Name = "Министерство на културата", Type = ContactType.Institution, City = "София", Address = "бул. „Александър Стамболийски“ 17" });
        var school = await contacts.SaveAsync(new Contact { Name = "ОУ „Васил Левски“", Type = ContactType.Institution, City = "с. Примерно" });
        var rib = await contacts.SaveAsync(new Contact { Name = "Регионална библиотека", Type = ContactType.Institution, City = "гр. Примерно" });
        var donor = await contacts.SaveAsync(new Contact { Name = "Иван Георгиев", Type = ContactType.Person, City = "с. Примерно", Phone = "0899 000 111" });

        async Task<Document> Doc(DocumentDirection dir, int monthsAgo, int day, string subject, Contact c, string type = "Писмо", DateTime? due = null,
            DocumentStatus status = DocumentStatus.Registered) =>
            await docs.RegisterAsync(new Document
            {
                Direction = dir, RegDate = Day(monthsAgo, day), Subject = subject, Correspondent = c.Name, ContactId = c.Id, DocumentType = type,
                DueDate = due, Status = status, DeliveryMethod = dir == DocumentDirection.Incoming ? DeliveryMethod.Email : DeliveryMethod.Post
            });

        // Хронологично, защото номерацията върви по реда на регистриране.
        await Doc(DocumentDirection.Incoming, 5, 8, "Указания за отчета за дейността", mk, "Указания", status: DocumentStatus.Completed);
        await Doc(DocumentDirection.Outgoing, 5, 20, "Годишен доклад за дейността", obshtina, "Доклад");
        await Doc(DocumentDirection.Incoming, 4, 3, "Покана за общински празник", obshtina, "Покана", status: DocumentStatus.Completed);
        await Doc(DocumentDirection.Incoming, 4, 9, "Молба за ползване на салона", school, "Молба", status: DocumentStatus.Completed);
        await Doc(DocumentDirection.Outgoing, 4, 15, "Искане за ползване на училищния салон", school);
        await Doc(DocumentDirection.Incoming, 3, 6, "Предложение за дарение на книги", donor, "Писмо", status: DocumentStatus.Completed);
        await Doc(DocumentDirection.Outgoing, 3, 9, "Благодарствено писмо за дарение", donor);
        await Doc(DocumentDirection.Incoming, 3, 16, "Покана за обучение на библиотекари", rib, "Покана", status: DocumentStatus.Completed);
        await Doc(DocumentDirection.Incoming, 3, 23, "Договор за финансиране на проект", mk, "Договор", status: DocumentStatus.Completed);
        await Doc(DocumentDirection.Outgoing, 3, 25, "Подписан договор за финансиране", mk, "Договор");
        await Doc(DocumentDirection.Incoming, 2, 11, "Методически указания за библиотеките", rib, "Указания");
        await Doc(DocumentDirection.Outgoing, 2, 17, "Заявка за междубиблиотечно заемане", rib);
        await Doc(DocumentDirection.Outgoing, 1, 4, "Предложение за културния календар", obshtina, "Предложение");
        await Doc(DocumentDirection.Incoming, 1, 12, "Потвърждение за включване в културния календар", obshtina, status: DocumentStatus.Completed);
        await Doc(DocumentDirection.Outgoing, 1, 19, "Междинен отчет по проекта", mk, "Отчет");
        var req = await Doc(DocumentDirection.Incoming, 0, Math.Max(1, today.Day - 3), "Искане за информация за броя на членовете", obshtina, "Искане", today.AddDays(5));
        await Doc(DocumentDirection.Incoming, 0, Math.Max(1, today.Day - 1), "Покана за участие във фолклорен фестивал", obshtina, "Покана", today.AddDays(12));

        await tasks.SaveAsync(new WorkTask { DocumentId = req.Id, Title = "Справка за членовете за общината", Resolution = "Да се изготви отговор.", DueDate = today.AddDays(4) });
        await tasks.SaveAsync(new WorkTask { Title = "Подготовка на празничния концерт", DueDate = today.AddDays(10) });

        var names = new[] { "Мария Петрова", "Георги Иванов", "Елена Димитрова", "Стоян Николов", "Петя Стоянова", "Николай Ангелов", "Радка Колева",
            "Димитър Христов", "Веселина Тодорова", "Иван Георгиев", "Цветана Маринова", "Христо Василев" };
        // Касова книга: начална наличност от хартиената книга и обичайните приходи и разходи.
        await cash.SetOpeningBalanceAsync(CashAccount.Cash, 320m);
        await cash.SetOpeningBalanceAsync(CashAccount.Bank, 2_450m);
        var project = await projects.SaveAsync(new Project
        {
            Name = "Българските библиотеки – съвременни центрове за четене и информираност", Funder = "Министерство на културата",
            ContractNumber = $"БСЦ-{year}-117", Status = ProjectStatus.Reporting, Budget = 3_000m, Grant = 2_700m,
            StartDate = Day(5, 1), EndDate = Day(1, 28), ReportDeadline = today.AddDays(18), Responsible = "Елена Димитрова"
        });
        async Task Entry(CashAccount acc, CashDirection dir, int monthsAgo, int day, decimal amount, string category, string text, string? doc = null,
            string? who = null, int? projectId = null) =>
            await cash.SaveAsync(new CashEntry
            {
                Account = acc, Direction = dir, Date = Day(monthsAgo, day), Amount = amount, Category = category, Description = text,
                DocumentNumber = doc, Counterparty = who, ProjectId = projectId
            });
        for (var m = 5; m >= 0; m--)
        {
            await Entry(CashAccount.Bank, CashDirection.Income, m, 3, 1_850m, "Държавна субсидия", "Субсидия за месеца", $"Извлечение {12 - m}", "Община Примерно");
            await Entry(CashAccount.Bank, CashDirection.Expense, m, 6, 1_420m, "Заплати", "Заплата на библиотекаря и секретаря", $"Платежно {20 - m}");
            await Entry(CashAccount.Bank, CashDirection.Expense, m, 7, 312.40m, "Осигуровки", "Осигурителни вноски", $"Платежно {30 - m}");
            await Entry(CashAccount.Bank, CashDirection.Expense, m, 18, 96.15m + m * 7, "Електроенергия, вода, отопление", "Ток и вода", $"Ф-{4410 + m}", "Доставчици");
            await Entry(CashAccount.Cash, CashDirection.Income, m, 12, 60m, "Наеми", "Наем на салона за тържество", $"ПКО-{40 - 2 * m:0000}", "Георги Иванов");
            await Entry(CashAccount.Cash, CashDirection.Expense, m, 20, 23.80m, "Материали и консумативи", "Хартия и консумативи", $"РКО-{20 - m:0000}", "Книжарница");
        }
        await Entry(CashAccount.Bank, CashDirection.Income, 5, 10, 2_160m, "Проекти", "Първо плащане по проекта", "Извлечение 7", "Министерство на културата", project.Id);
        await Entry(CashAccount.Bank, CashDirection.Expense, 3, 14, 1_480.60m, "Библиотечен фонд", "Закупени книги по проекта", "Ф-0000921", "Книжарница „Пегас“", project.Id);
        await Entry(CashAccount.Bank, CashDirection.Expense, 2, 9, 690m, "Външни услуги", "Детски летни четения – водещ", "Ф-0000077", null, project.Id);
        await cash.TransferAsync(CashAccount.Cash, Day(1, 25), 150m, "Вносна бележка", null);

        await donations.SaveAsync(new Donation { Date = Day(3, 6), DonorName = "Иван Георгиев", Kind = DonationKind.InKind, Items = "42 книги – художествена литература", Amount = 210m, DonorAddress = "с. Примерно" });
        await donations.SaveAsync(new Donation { Date = Day(1, 10), DonorName = "Строител Примерно ООД", DonorType = DonorType.Company, Amount = 500m, Account = CashAccount.Bank,
            Purpose = "за ремонт на покрива на читалището" });
        await donations.SaveAsync(new Donation { Date = Day(0, 2), DonorName = "Петя Стоянова", Amount = 50m, Purpose = "за празничния концерт" });

        await donations.SaveAsync(new Donation { Date = Day(5, 19), DonorName = "Цветана Маринова", Kind = DonationKind.InKind, Items = "3 възрожденски престилки", Amount = 150m, DonorAddress = "с. Примерно" });
        await donations.SaveAsync(new Donation { Date = Day(4, 11), DonorName = "Георги Иванов", Amount = 100m, Purpose = "за нови книги" });
        await donations.SaveAsync(new Donation { Date = Day(2, 21), DonorName = "Агро Примерно ЕООД", DonorType = DonorType.Company, Amount = 300m, Account = CashAccount.Bank,
            Purpose = "за костюми на танцовия състав" });

        await projects.SaveAsync(new Project
        {
            Name = "Детски летни четения", Funder = "Община Примерно", ContractNumber = $"КК-{year}-08", Status = ProjectStatus.InProgress, Budget = 1_200m, Grant = 1_000m,
            StartDate = Day(2, 1), EndDate = today.AddDays(120), ReportDeadline = today.AddDays(150), Responsible = "Елена Димитрова"
        });
        await projects.SaveAsync(new Project
        {
            Name = "Жива традиция – фолклор за деца", Funder = "Национален фонд „Култура“", Status = ProjectStatus.Submitted, Budget = 5_000m, SubmittedOn = Day(1, 14), Responsible = "Николай Ангелов"
        });

        await members.SetDefaultDuesAsync(10m);
        for (var i = 0; i < names.Length; i++)
        {
            var m = await members.SaveAsync(new Member { FullName = names[i], JoinedOn = new DateTime(year - 3 + i % 3, 1 + i % 12, 10), Address = "с. Примерно" });
            if (i % 4 != 3) await members.PayAsync(m.Id, year, 10m, Day(i % 6, 5 + i), $"К-{100 + i}");
        }

        foreach (var (name, pos) in new[] { ("Мария Петрова", "Председател"), ("Георги Иванов", "Член"), ("Елена Димитрова", "Член") })
            await meetings.SaveMemberAsync(new BodyMember { Body = GoverningBody.Board, Name = name, Position = pos, MandateFrom = new DateTime(year - 2, 3, 15), MandateTo = new DateTime(year + 1, 3, 15) });
        foreach (var name in new[] { "Стоян Николов", "Петя Стоянова", "Радка Колева" })
            await meetings.SaveMemberAsync(new BodyMember { Body = GoverningBody.AuditCommittee, Name = name, MandateFrom = new DateTime(year - 2, 3, 15), MandateTo = new DateTime(year + 1, 3, 15) });

        await meetings.SaveAsync(new Meeting
        {
            Body = GoverningBody.Board, Date = Day(2, 14).AddHours(18), Place = "Читалищната сграда", Status = MeetingStatus.Held, Present = 3, Members = 3,
            Agenda = "1. Подготовка на празниците.\n2. Разни.", Chair = "Мария Петрова", Secretary = "Елена Димитрова",
            Decisions = [new MeetingDecision { Text = "Да се организира празничен концерт.", Vote = "единодушно", Responsible = "Мария Петрова", DueDate = today.AddDays(10) }]
        });
        await meetings.SaveAsync(new Meeting { Body = GoverningBody.GeneralAssembly, Date = today.AddDays(30).Date.AddHours(17), Place = "Читалищната сграда", Status = MeetingStatus.Planned,
            Agenda = "1. Отчет за дейността.\n2. Приемане на плана за следващата година." });

        foreach (var (months, day, body, agenda, decision, present) in new[]
                 {
                     (5, 9, GoverningBody.Board, "1. Кандидатстване по проекти.\n2. Лятна програма.", "Да се кандидатства с проект за нови книги.", 3),
                     (3, 22, GoverningBody.AuditCommittee, "1. Проверка на касата за полугодието.", "Приема констативния протокол от проверката.", 3),
                     (1, 18, GoverningBody.Board, "1. План за дейността.\n2. Ремонт на покрива.", "Приема плана за дейността за следващата година.", 3)
                 })
            await meetings.SaveAsync(new Meeting
            {
                Body = body, Date = Day(months, day).AddHours(17), Place = "Читалищната сграда", Status = MeetingStatus.Held, Present = present, Members = 3, Agenda = agenda,
                Chair = body == GoverningBody.Board ? "Мария Петрова" : "Стоян Николов", Secretary = body == GoverningBody.Board ? "Елена Димитрова" : "Радка Колева",
                Decisions = [new MeetingDecision { Text = decision, Vote = "единодушно", IsDone = true }]
            });

        var choir = await activities.SaveGroupAsync(new ActivityGroup { Name = "Певческа група „Българка“", Kind = GroupKind.Amateur, Leader = "Радка Колева", Participants = 14, AgeGroup = "възрастни", Schedule = "вторник и четвъртък, 18:00" });
        var dance = await activities.SaveGroupAsync(new ActivityGroup { Name = "Детски танцов състав", Kind = GroupKind.Amateur, Leader = "Николай Ангелов", Participants = 22, AgeGroup = "деца", Schedule = "събота, 10:00" });
        await activities.SaveGroupAsync(new ActivityGroup { Name = "Клуб по народни танци", Kind = GroupKind.Club, Leader = "Николай Ангелов", Participants = 18 });
        var concert = await activities.SaveEventAsync(new CulturalEvent { Date = Day(4, 24), Title = "Концерт на открито", Kind = EventKind.Concert, Place = "Салонът на читалището", GroupId = choir.Id, Participants = 30, Audience = 120 });
        await activities.SaveEventAsync(new CulturalEvent { Date = Day(3, 1), Title = "Фолклорен фестивал", Kind = EventKind.Festival, Place = "гр. Примерно", GroupId = dance.Id, Participants = 22, Audience = 400, Awards = "Втора награда" });
        await activities.SaveEventAsync(new CulturalEvent { Date = Day(1, 15), Title = "Среща с местен автор", Kind = EventKind.Library, Place = "Библиотеката", Audience = 35 });

        await activities.SaveEventAsync(new CulturalEvent { Date = Day(5, 12), Title = "Изложба „Стари занаяти“", Kind = EventKind.Exhibition, Place = "Фоайето на читалището", Participants = 9, Audience = 85 });
        await activities.SaveEventAsync(new CulturalEvent { Date = Day(3, 18), Title = "Работилница за шевици", Kind = EventKind.Educational, Place = "Библиотеката", Participants = 16, Audience = 20 });
        await activities.SaveEventAsync(new CulturalEvent { Date = Day(2, 5), Title = "Празник на селото", Kind = EventKind.Holiday, Place = "Площадът", GroupId = dance.Id, Participants = 40, Audience = 350 });
        await activities.SaveEventAsync(new CulturalEvent { Date = Day(1, 27), Title = "Вечер на народната песен", Kind = EventKind.Concert, Place = "Салонът на читалището", GroupId = choir.Id, Participants = 14, Audience = 110 });

        await inventory.SaveAsync(new InventoryItem { Name = "Лаптоп", Category = "Техника", UnitPrice = 650m, AcquiredOn = new DateTime(year - 1, 9, 1), Source = InventorySource.Purchase, Location = "Канцелария", ResponsiblePerson = "Мария Петрова" });
        await inventory.SaveAsync(new InventoryItem { Name = "Народна носия (женска)", Category = "Носии", Quantity = 12, UnitPrice = 180m, AcquiredOn = new DateTime(year - 2, 4, 1), Source = InventorySource.Project, Location = "Гардероб" });
        await inventory.SaveAsync(new InventoryItem { Name = "Стол", Category = "Обзавеждане", Quantity = 80, UnitPrice = 25m, AcquiredOn = new DateTime(year - 5, 1, 15), Source = InventorySource.Donation, Location = "Салон" });

        foreach (var (name, category, qty, price, place, source) in new[]
                 {
                     ("Озвучителна система", "Техника", 1, 1_240m, "Салон", InventorySource.Project),
                     ("Безжичен микрофон", "Техника", 4, 95m, "Салон", InventorySource.Purchase),
                     ("Мултимедиен проектор", "Техника", 1, 580m, "Салон", InventorySource.Project),
                     ("Народна носия (детска)", "Носии", 22, 110m, "Гардероб", InventorySource.Donation),
                     ("Библиотечен стелаж", "Обзавеждане", 14, 135m, "Библиотека", InventorySource.Purchase),
                     ("Маса за четене", "Обзавеждане", 6, 90m, "Библиотека", InventorySource.Purchase),
                     ("Пиано", "Музикални инструменти", 1, 1_800m, "Репетиционна", InventorySource.Donation)
                 })
            await inventory.SaveAsync(new InventoryItem { Name = name, Category = category, Quantity = qty, UnitPrice = price, AcquiredOn = new DateTime(year - 1, 10, 5), Source = source, Location = place, ResponsiblePerson = "Мария Петрова" });

        // Зали, график и наеми
        var salon = await halls.SaveHallAsync(new Hall { Name = "Голям салон", Capacity = 180, HourlyRate = 25m });
        var library = await halls.SaveHallAsync(new Hall { Name = "Библиотека", Capacity = 30, HourlyRate = 10m });
        var rehearsal = await halls.SaveHallAsync(new Hall { Name = "Репетиционна", Capacity = 20 });
        var tuesday = today.AddDays(((int)DayOfWeek.Tuesday - (int)today.DayOfWeek + 6) % 7 + 1); // следващият вторник (не днес)
        var choirBooking = await halls.SaveBookingAsync(new HallBooking { HallId = rehearsal.Id, Start = tuesday.AddHours(18), End = tuesday.AddHours(20), Kind = BookingKind.Internal, Title = "Репетиция на певческата група", Organizer = "Радка Колева" });
        await halls.RepeatWeeklyAsync(choirBooking.Id, tuesday.AddDays(35));
        var party = Day(1, 20);
        var rent = await halls.SaveBookingAsync(new HallBooking { HallId = salon.Id, Start = party.AddHours(12), End = party.AddHours(17), Kind = BookingKind.Rental, Title = "Рожден ден", Organizer = "Георги Иванов", Phone = "0888 555 111", Price = 125m });
        await halls.PayAsync(rent.Id, party, CashAccount.Cash, "ПКО-0040");
        var training = Day(0, 1);
        await halls.SaveBookingAsync(new HallBooking { HallId = library.Id, Start = training.AddHours(9), End = training.AddHours(10), Kind = BookingKind.Rental, Title = "Фирмено обучение", Organizer = "Агро Примерно ЕООД", Price = 10m });
        var ball = today.AddDays(10);
        await halls.SaveBookingAsync(new HallBooking { HallId = salon.Id, Start = ball.AddHours(19), End = ball.AddHours(23), Kind = BookingKind.Rental, Title = "Семейно тържество", Organizer = "Стоян Николов", Price = 100m });

        for (var w = 0; w < 2; w++)
        {
            var saturday = today.AddDays(((int)DayOfWeek.Saturday - (int)today.DayOfWeek + 6) % 7 + 1 + w * 7);
            await halls.SaveBookingAsync(new HallBooking { HallId = salon.Id, Start = saturday.AddHours(10), End = saturday.AddHours(12), Kind = BookingKind.Internal, Title = "Репетиция на детския танцов състав", Organizer = "Николай Ангелов" });
        }
        var reading = today.AddDays(6);
        await halls.SaveBookingAsync(new HallBooking { HallId = library.Id, Start = reading.AddHours(16), End = reading.AddHours(17), Kind = BookingKind.Internal, Title = "Час на детската книга", Organizer = "Елена Димитрова" });

        // Доброволен труд
        await volunteers.SaveAsync(new VolunteerWork { Date = Day(4, 24), VolunteerName = "Петя Стоянова", Hours = 4, Activity = "Подготовка и подреждане на салона за концерта", EventId = concert.Id });
        await volunteers.SaveAsync(new VolunteerWork { Date = Day(4, 24), VolunteerName = "Иван Георгиев", Hours = 3.5m, Activity = "Озвучаване на концерта", EventId = concert.Id });
        await volunteers.SaveAsync(new VolunteerWork { Date = Day(2, 10), VolunteerName = "Петя Стоянова", Hours = 2, Activity = "Подреждане на дарените книги в библиотеката" });
        await volunteers.SaveAsync(new VolunteerWork { Date = Day(1, 5), VolunteerName = "Мила Николова", Hours = 6, Activity = "Боядисване на репетиционната" });
        await volunteers.SaveAsync(new VolunteerWork { Date = Day(0, 1), VolunteerName = "Мила Николова", Hours = 1.5m, Activity = "Украса за празника" });

        // Приключени месеци в касата (по-старите), за да се вижда как изглежда.
        for (var m = 5; m >= 2; m--) await cash.CloseMonthAsync(CashAccount.Cash, today.AddMonths(-m).Year, today.AddMonths(-m).Month);
    }
}
