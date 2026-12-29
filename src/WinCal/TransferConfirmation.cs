using WinCal.Core.Model;
using WinCal.Core.Sync;

namespace WinCal;

/// <summary>Все изменяемые поля, с которыми пользователь видел предпросмотр.
/// Полное описание живёт только в памяти до отмены или принятия решения.</summary>
internal sealed record TransferChoice(string Id, string Revision, CalendarInfo Source, CalendarInfo Destination,
    bool WholeSeries, EventEdit Edit)
{
    internal static bool CanCopy(CalEvent item) =>
        item.CanEdit && !item.Scheduled &&
        item.Attendees.Count == 0 && !string.IsNullOrEmpty(item.Revision);

    internal static bool AllowsMove(CalendarInfo? source) =>
        source is { CanEdit: true, CanDelete: true } &&
        source.EffectiveRights is not ({ CanEdit: false } or { CanDelete: false });

    internal static bool CanMove(CalEvent item, CalendarInfo? source) =>
        CanCopy(item) && item.CanDelete && AllowsMove(source);

    internal static bool CanCreate(CalendarInfo target) => target.CanCreate && target.EffectiveRights?.CanCreate != false;

    internal static TransferChoice Resolve(CalendarSnapshot snapshot, CalendarCommand cmd, out CalEvent target)
    {
        target = CalendarCommands.Resolve(snapshot, cmd);
        var source = CalendarCommands.Calendar(snapshot, target.CalendarId);
        var destination = CalendarCommands.Calendar(snapshot, cmd.CalendarId);
        if (!CanCopy(target) || source.Source != target.Source || destination.Id == source.Id ||
            !CanCreate(destination) || cmd.Notify || cmd.FromSearch || cmd.Reminders != null ||
            cmd.Attendees != null || cmd.Response != null)
            throw new InvalidOperationException("Событие или выбранный календарь недоступны для копирования и переноса.");
        if (snapshot.Failures.Any(f => f.Source == source.Source || f.Source == destination.Source))
            throw new InvalidOperationException("Проверь синхронизацию обоих календарей и обнови данные.");
        var edit = CalendarCommands.ParseEdit(cmd, false);
        if (target.Recurring != (cmd.WholeSeries == true) || target.Recurring && !edit.IsEmpty)
            throw new InvalidOperationException("Повторяющуюся встречу можно выбрать только всем рядом без правок.");
        return new(target.Key, target.Revision!, source, destination, target.Recurring, edit);
    }
}

/// <summary>Общий диалог предлагает две команды, но допускает одну запись.
/// Сравниваем и версию встречи, и то, куда и с какими правками её отправят.</summary>
internal sealed class TransferApproval(TransferChoice choice, DateTime now)
{
    internal string Token { get; } = Guid.NewGuid().ToString("D");
    internal DateTime ExpiresUtc { get; } = now.AddMinutes(5);
    internal bool RequiresDisclosure => choice.Source.Source == CalendarSource.ICloud &&
        choice.Destination.Source == CalendarSource.Exchange;
    private bool _consumed;

    internal void Authorize(TransferChoice submitted, CalendarCommand cmd, TransferMode mode, DateTime utc)
    {
        if (_consumed || utc >= ExpiresUtc || utc < now || Token != cmd.PreviewToken || choice != submitted)
            throw new InvalidOperationException("Подтверждение устарело. Открой предпросмотр заново.");
        _consumed = true;
        if (RequiresDisclosure && !cmd.DisclosureConfirmed)
            throw new InvalidOperationException("Подтверди передачу сведений в рабочий календарь.");
        if (mode == TransferMode.Move && !TransferChoice.AllowsMove(choice.Source))
            throw new InvalidOperationException("Нет права на удаление исходной записи. Можно сделать копию.");
    }
}

internal sealed record TransferConfirmation(string RequestId, TransferApproval Approval, PreparedTransfer Prepared)
{
    private static string Local(DateTime utc) => utc.ToLocalTime().ToString("s");
    internal DateTime SourceStart => Prepared.Target.StartUtc;
    internal DateTime TargetStart => Prepared.Edit.StartUtc ?? SourceStart;

    internal object ForWindow() => ForWindow(RequestId, Approval, Prepared.Preview, SourceStart, TargetStart);

    internal static object ForWindow(string requestId, TransferApproval approval, TransferPreview preview,
        DateTime sourceStart, DateTime targetStart)
    {
        return new
        {
            requestId, ok = true, approval.Token, approval.ExpiresUtc, approval.RequiresDisclosure,
            preview.Subject, startLocal = Local(preview.StartUtc), endLocal = Local(preview.EndUtc),
            sourceStartLocal = Local(sourceStart), targetStartLocal = Local(targetStart),
            preview.Recurring, preview.RecurrenceText,
            dates = preview.NextUtc.Select(Local), excluded = preview.DeletedUtc.Select(Local),
            changed = preview.ModifiedUtc.Select(Local),
            sourceReminders = preview.SourceReminders, targetReminders = preview.Reminders,
            preview.Warnings, preview.Private, preview.Free, preview.HasBody, preview.HasLocation,
            preview.SourceZone, preview.TargetZone, preview.CanMove, preview.CanCopy,
            preview.MoveReason, preview.CopyReason,
        };
    }
}
