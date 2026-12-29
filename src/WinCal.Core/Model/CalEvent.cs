namespace WinCal.Core.Model;

/// <summary>Откуда событие.</summary>
public enum CalendarSource
{
    Exchange,
    ICloud,
}

/// <summary>
/// Ответ на приглашение. Определяет вид события в сетке: принятое рисуется
/// сплошной заливкой, «возможно» — штриховкой цветом календаря, «нет ответа» —
/// серой штриховкой.
/// </summary>
public enum ResponseKind
{
    /// <summary>Приглашения нет — обычное событие или личный блок.</summary>
    None,
    Accepted,
    Tentative,
    Declined,
    NoResponse,
    Organizer,
    /// <summary>Exchange не раскрывает чужие ответы тому, кто не организатор.</summary>
    Unknown,
}

public sealed record Attendee(
    string Name,
    string? Email,
    ResponseKind Response,
    bool Optional,
    bool Organizer);

/// <summary>
/// Правка события. Заполнено только то, что изменили: пустое поле означает
/// «не трогать». Это не экономия — тело встречи приходит очищенным текстом,
/// и запись его обратно без нужды стёрла бы вёрстку приглашения.
/// </summary>
public sealed record EventEdit
{
    public string? Subject { get; init; }

    /// <summary>Начало и окончание меняются только вместе.</summary>
    public DateTime? StartUtc { get; init; }
    public DateTime? EndUtc { get; init; }

    /// <summary>Пустая строка — стереть описание.</summary>
    public string? Body { get; init; }

    /// <summary>
    /// Новый состав участников целиком, адресами. Только Exchange: в iCloud
    /// рассылкой управляет сервер Apple, и участников там приложение не трогает.
    /// </summary>
    public IReadOnlyList<string>? Attendees { get; init; }

    /// <summary>
    /// Новый набор напоминаний целиком, в минутах до начала; пустой список —
    /// не напоминать. Напоминание личное: о нём никто, кроме владельца
    /// календаря, не узнаёт, поэтому оно меняется и у чужих встреч.
    /// </summary>
    public IReadOnlyList<int>? Reminders { get; init; }

    public bool TimeChanged => StartUtc is not null && EndUtc is not null;

    public bool IsEmpty =>
        Subject is null && !TimeChanged && Body is null && Attendees is null && Reminders is null;
}

/// <summary>Права, о которых сервер сообщил для папки календаря.
/// Для отдельного события могут действовать дополнительные ограничения.</summary>
public sealed record CalendarPermissions(bool CanCreate, bool CanEdit, bool CanDelete);

public sealed record CalendarInfo
{
    public required string Id { get; init; }
    public required CalendarSource Source { get; init; }
    public required string Name { get; init; }

    /// <summary>Цвет в формате #RRGGBB. iCloud отдаёт свой, Exchange — нет.</summary>
    public required string Color { get; init; }

    /// <summary>Можно ли создавать события в этом календаре.</summary>
    public bool CanCreate { get; init; } = true;
    public bool CanEdit { get; init; } = true;
    public bool CanDelete { get; init; } = true;

    /// <summary>Для диагностики. Отсутствие сведений о правах не означает запрет.</summary>
    public CalendarPermissions? EffectiveRights { get; init; }

    public string Group => Source.DisplayName();
}

public sealed record CalEvent
{
    /// <summary>
    /// Ключ события: источник, календарь, идентификатор и начало.
    ///
    /// Начало входит в ключ не для красоты. В Exchange <c>ItemId</c> меняется
    /// при любой правке встречи, а в iCloud один <c>UID</c> приходится на все
    /// повторы — без времени начала повторы слиплись бы в одно событие.
    /// Побочный плюс: перенос встречи считается новым событием, и уведомление
    /// о нём придёт заново.
    /// </summary>
    public string Key => $"{Source}|{CalendarId}|{ExternalId}|{StartUtc:O}";

    public required CalendarSource Source { get; init; }
    public required string CalendarId { get; init; }
    public required string ExternalId { get; init; }

    /// <summary>iCalendar UID общей встречи или ряда. Не заменяет ID для записи.</summary>
    public string? SeriesUid { get; init; }

    /// <summary>Исходное время вхождения ряда, даже если его перенесли.</summary>
    public DateTime? OriginalStartUtc { get; init; }

    /// <summary>Версия при открытии формы. Для Exchange — ChangeKey, для CalDAV — ETag.</summary>
    public string? Revision { get; init; }

    /// <summary>
    /// Адрес ресурса у источника. Для iCloud это путь к .ics — имя файла
    /// назначает сервер, и вывести его из UID нельзя. Для Exchange не нужен.
    /// </summary>
    public string? ResourceUrl { get; init; }

    public required string Subject { get; init; }
    public required DateTime StartUtc { get; init; }
    public required DateTime EndUtc { get; init; }
    public bool AllDay { get; init; }
    public bool Free { get; init; }
    public bool BlocksTime => !Free && MyResponse != ResponseKind.Declined;

    public bool ConflictsWith(CalEvent other) =>
        other.BlocksTime && other.StartUtc < EndUtc && other.EndUtc > StartUtc &&
        (other.StartUtc != StartUtc || other.ExternalId != ExternalId ||
         other.Source != Source || other.CalendarId != CalendarId);

    public string? Location { get; init; }
    /// <summary>Все веб-ссылки из исходных полей, включая текст за пределами превью.</summary>
    public IReadOnlyList<string> LinkSources { get; init; } = [];
    /// <summary>Первая конференция штатного сервиса. Остальные варианты выбирает MeetingLinks.Resolve.</summary>
    public string? JoinUrl { get; init; }
    public string? Body { get; init; }

    // Только для локального поиска. Не расширяем превью в окне и список
    // контактов, который доступен через CalendarPipe другим программам.
    internal string? SearchBody { get; init; }
    internal SearchPeople? SearchPeople { get; init; }

    public string? OrganizerName { get; init; }
    public string? OrganizerEmail { get; init; }
    public IReadOnlyList<Attendee> Attendees { get; init; } = [];
    public ResponseKind MyResponse { get; init; } = ResponseKind.None;

    public bool Recurring { get; init; }

    /// <summary>Готовая строка вида «по неделям» — правило целиком не разбираем.</summary>
    public string? RecurrenceText { get; init; }

    /// <summary>
    /// Напоминания: за сколько минут до начала, раньшие первыми. Ноль — в
    /// момент начала, отрицательное — уже после. Пустой список значит, что
    /// событие напоминаний не просит. В Exchange напоминание одно, в iCloud
    /// их бывает несколько. Локальные напоминания WinCal хранятся отдельно.
    /// </summary>
    public IReadOnlyList<int> Reminders { get; init; } = [];

    public bool Private { get; init; }

    /// <summary>
    /// Отвечать на приглашение можно только в Exchange: в iCloud ответы через
    /// CalDAV работают ненадёжно.
    /// </summary>
    public bool CanRespond =>
        Source == CalendarSource.Exchange &&
        MyResponse is ResponseKind.Accepted or ResponseKind.Tentative
                   or ResponseKind.Declined or ResponseKind.NoResponse;

    /// <summary>
    /// У события в iCloud есть участники. Изменения таким сервер Apple
    /// рассылает сам, не спрашивая, поэтому править их приложение не берётся.
    /// </summary>
    public bool Scheduled { get; init; }

    private bool WritableICloudResource => Source == CalendarSource.ICloud && ResourceUrl is not null && !Scheduled;

    public bool CanDelete => ExternalId.Length > 0 && (Source == CalendarSource.Exchange || WritableICloudResource);

    /// <summary>
    /// Править можно только своё. Чужая встреча в Exchange — копия: правка
    /// осталась бы у себя и затёрлась следующим обновлением от организатора.
    /// События на весь день пока не правятся: у них дата вместо времени и
    /// свои правила границ в обоих источниках.
    /// </summary>
    public bool CanEdit =>
        !AllDay && ExternalId.Length > 0 && Source switch
        {
            CalendarSource.Exchange => MyResponse is not (ResponseKind.Accepted or ResponseKind.Tentative
                                                          or ResponseKind.Declined or ResponseKind.NoResponse),
            _ => WritableICloudResource,
        };

    /// <summary>
    /// Напоминание меняется шире, чем остальное. В Exchange оно личное и у
    /// чужой встречи: правка уходит без рассылки и следующим обновлением от
    /// организатора не затирается. В iCloud событие с участниками не трогаем
    /// вовсе — по той же причине, что и в <see cref="CanEdit"/>. У событий на
    /// весь день уведомлений нет, и напоминание там ничего бы не значило.
    /// </summary>
    public bool CanSetReminders =>
        !AllDay && ExternalId.Length > 0 && (Source == CalendarSource.Exchange || WritableICloudResource);

    public bool MultipleReminders => Source == CalendarSource.ICloud;
}
