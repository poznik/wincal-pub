using WinCal.Core.Sources;

namespace WinCal.Core.Model;

public enum TransferMode { Copy, Move }

/// <summary>Только сведения для подтверждения. Текста описания и адресов здесь нет.</summary>
public sealed record TransferPreview(
    string Subject, DateTime StartUtc, DateTime EndUtc, bool Recurring, string? RecurrenceText,
    int[] Reminders, IReadOnlyList<DateTime> DeletedUtc, IReadOnlyList<DateTime> ModifiedUtc,
    IReadOnlyList<DateTime> NextUtc, bool Private, bool Free, bool HasBody, bool HasLocation,
    string[] Warnings, string SourceZone, string TargetZone, bool CanMove, bool CanCopy,
    string? MoveReason, string? CopyReason)
{
    // У абсолютного VALARM момент не меняется. При правке начала изменится
    // разница в минутах между встречей и напоминанием.
    public int[] SourceReminders { get; init; } = Reminders;
}

/// <summary>Одноразовое подтверждение внутри процесса. В интерфейс передаётся только Preview.</summary>
public sealed class PreparedTransfer
{
    private readonly ExchangeSource? _exchange;
    private readonly ICloudSource _cloud;
    private readonly string _localZone;
    private int _used;

    internal PreparedTransfer(ExchangeSource? exchange, ICloudSource cloud, CalEvent target,
        CalendarInfo source, CalendarInfo destination, EventEdit edit, TransferInspection inspection)
    {
        (_exchange, _cloud, _localZone) = (exchange, cloud, TimeZoneInfo.Local.Id);
        (Target, Source, Destination, Edit) = (target, source, destination, edit);
        (Preview, MasterRevision) = (inspection.Preview, inspection.MasterRevision);
    }

    public CalEvent Target { get; }
    public CalendarInfo Source { get; }
    public CalendarInfo Destination { get; }
    public EventEdit Edit { get; }
    public TransferPreview Preview { get; }
    internal string MasterRevision { get; }

    internal void Consume(ExchangeSource? exchange, ICloudSource cloud)
    {
        if (Interlocked.Exchange(ref _used, 1) != 0 || !ReferenceEquals(_exchange, exchange) ||
            !ReferenceEquals(_cloud, cloud) || _localZone != TimeZoneInfo.Local.Id)
            throw new InvalidOperationException("Подтверждение устарело. Открой предпросмотр заново.");
    }
}

// На первом чтении действие не сохраняем. После подтверждения ещё раз проверяем
// версии и права. Пишем именно из данных, полученных при втором чтении.
internal sealed record TransferInspection(TransferPreview Preview, string MasterRevision,
    Func<TransferMode, CancellationToken, Task<string>> Write);

public sealed class CalendarTransfer(ExchangeSource? exchange, ICloudSource? icloud)
{
    private ICloudSource Cloud => icloud ?? throw new InvalidOperationException("iCloud не настроен.");
    private ExchangeSource Exchange => exchange ?? throw new InvalidOperationException("Exchange не настроен.");

    public async Task<PreparedTransfer> PrepareAsync(CalEvent target, CalendarInfo source,
        CalendarInfo destination, EventEdit edit, CancellationToken ct = default)
    {
        var inspection = await InspectAsync(target, source, destination, edit, ct).ConfigureAwait(false);
        return new PreparedTransfer(exchange, Cloud, target, source, destination, edit, inspection);
    }

    public async Task<string> ExecuteAsync(PreparedTransfer prepared, TransferMode mode, CancellationToken ct = default)
    {
        prepared.Consume(exchange, Cloud);
        CheckMode(prepared.Preview, mode);
        var current = await InspectAsync(prepared.Target, prepared.Source, prepared.Destination,
            prepared.Edit, ct).ConfigureAwait(false);
        // У экземпляра Exchange свой ChangeKey, он не заменяет проверку ключа мастера.
        if (current.MasterRevision != prepared.MasterRevision)
            throw new InvalidOperationException("Ряд изменился. Открой предпросмотр заново.");
        CheckMode(current.Preview, mode);
        ct.ThrowIfCancellationRequested();
        return await current.Write(mode, ct).ConfigureAwait(false);
    }

    private static void CheckMode(TransferPreview preview, TransferMode mode)
    {
        if (mode == TransferMode.Move && !preview.CanMove) throw new InvalidOperationException(preview.MoveReason);
        if (mode == TransferMode.Copy && !preview.CanCopy) throw new InvalidOperationException(preview.CopyReason);
        if (mode is not (TransferMode.Copy or TransferMode.Move))
            throw new InvalidOperationException("Неизвестное действие с календарём.");
    }

    internal static bool AllowMove(CalendarInfo calendar) =>
        calendar.CanEdit && calendar.CanDelete && calendar.EffectiveRights is not ({ CanEdit: false } or { CanDelete: false });

    private static void CheckDestination(CalendarInfo destination)
    {
        if (!destination.CanCreate || destination.EffectiveRights is { CanCreate: false })
            throw new InvalidOperationException("В выбранном календаре нельзя создавать события.");
    }

    internal const string NoMove = "Нет прав на изменение и удаление исходной записи. Можно сделать копию.";

    private async Task<TransferInspection> InspectAsync(CalEvent target, CalendarInfo source,
        CalendarInfo destination, EventEdit edit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (target.CalendarId != source.Id || source.Source != target.Source || destination.Id == source.Id ||
            !Enum.IsDefined(source.Source) || !Enum.IsDefined(destination.Source) ||
            source.Source == CalendarSource.Exchange && destination.Source == CalendarSource.Exchange)
            throw new InvalidOperationException("Выбери другой доступный календарь.");
        if (!target.CanEdit || target.Scheduled || target.Attendees.Count != 0 || target.AllDay ||
            string.IsNullOrEmpty(target.Revision) || edit.Attendees != null || edit.Reminders != null)
            throw new InvalidOperationException("Можно выбрать только своё событие со временем, без участников и с известной версией.");
        if (target.Recurring && !edit.IsEmpty)
            throw new InvalidOperationException("Измени ряд и перенеси его отдельно.");
        if (edit.Subject?.Trim().Length == 0 || edit.StartUtc.HasValue != edit.EndUtc.HasValue ||
            edit.StartUtc is { } start && (start.Kind != DateTimeKind.Utc ||
                edit.EndUtc!.Value.Kind != DateTimeKind.Utc || edit.EndUtc <= start))
            throw new InvalidOperationException("Проверь тему, начало и окончание встречи.");
        CheckDestination(destination);
        var canMove = target.CanDelete && AllowMove(source);
        if (source.Source == destination.Source)
            return await Cloud.InspectNativeAsync(target, destination.Id, edit, canMove, ct).ConfigureAwait(false);

        var folder = (await Exchange.GetCalendarsAsync(ct).ConfigureAwait(false)).Single();
        var fromExchange = target.Source == CalendarSource.Exchange;
        if (folder.Id != (fromExchange ? source.Id : destination.Id))
            throw new InvalidOperationException("Календарь Exchange изменился. Обнови календари.");

        EventSeries original;
        if (fromExchange)
        {
            canMove &= AllowMove(folder);
            original = await Exchange.ReadTransferAsync(target, ct).ConfigureAwait(false);
        }
        else
        {
            CheckDestination(folder);
            var read = await Cloud.ReadForExchangeAsync(target, ct).ConfigureAwait(false);
            canMove &= AllowMove(read.Calendar);
            original = read.Series;
        }
        var result = EventTransfer.Apply(target, edit, original);
        if (result.EndUtc <= result.StartUtc)
            throw new InvalidOperationException("У события нет определённой длительности.");

        Func<CancellationToken, Task<string>> create;
        Func<CancellationToken, Task> remove;
        string zone;
        if (fromExchange)
        {
            create = await Cloud.PrepareCreateAsync(destination.Id, result, ct).ConfigureAwait(false);
            remove = token => Exchange.DeleteEventAsync(target, target.Recurring, original.Revision, token);
            zone = result.Rule == null ? "UTC" : ICloudSource.LocalZoneId();
        }
        else
        {
            ExchangeSource.ValidateTransfer(result);
            // EWS сначала сохраняет мастер, затем удаляет отдельные вхождения
            // в созданной копии. Проверяем права назначения до её создания.
            if (result.DeletedUtc.Count > 0 && (!destination.CanDelete || destination.EffectiveRights?.CanDelete == false ||
                !folder.CanDelete || folder.EffectiveRights?.CanDelete == false))
                throw new InvalidOperationException("В календаре Exchange нет права удалить пропущенные даты нового ряда.");
            create = token => Exchange.CreateTransferAsync(result, token);
            remove = token => Cloud.DeleteEventAsync(target, target.Recurring, token);
            zone = FixedZone(result.StartUtc);
        }

        var next = ICloudSource.TransferDates(result, target.StartUtc, ct);
        var preview = new TransferPreview(result.Subject, result.StartUtc, result.EndUtc, result.Rule != null,
            result.Rule?.Description(), [.. result.Reminders], result.DeletedUtc, [], next,
            result.Private, result.Free, !string.IsNullOrEmpty(result.Body), !string.IsNullOrEmpty(result.Location),
            fromExchange && !string.IsNullOrEmpty(result.Body)
                ? ["Описание перейдёт как обычный текст, без оформления Exchange."] : [],
            original.SourceZone ?? TimeZoneInfo.Local.DisplayName, zone, canMove, true, canMove ? null : NoMove, null);

        return new TransferInspection(preview, original.Revision!, (mode, token) =>
            EventTransfer.WriteAsync(() => create(token), mode == TransferMode.Move ? () => remove(token) : null));
    }

    private static string FixedZone(DateTime utc)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(utc);
        return $"UTC{(offset < TimeSpan.Zero ? "−" : "+")}{offset.Duration():hh\\:mm} (фиксированное смещение)";
    }
}
