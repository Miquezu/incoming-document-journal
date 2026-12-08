using Journal.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Journal.Data;

internal sealed record NetworkQueueFile(string Name, string? Error);
internal sealed record NetworkQueueRow(Guid Id, bool IsProject, string Name, string? Error, bool CanRetry, NetworkQueueFile[] Files)
{
    public string Scope => IsProject ? "Проект" : "Документ";
    public string Status => !CanRetry ? "Требуется действие" : Error is not null || Files.Any(f => f.Error is not null) ? "Ошибка копирования" : "Ожидает копирования";
    public string Details => string.Join("\n", new[] { Error }.Concat(
        Files.Select(f => f.Error is null ? f.Name : $"{f.Name} — {f.Error}")).Where(s => !string.IsNullOrEmpty(s)));
}

internal static class NetworkQueue
{
    internal static async Task<NetworkQueueRow[]> Read(JournalDbContext db)
    {
        var mail = await db.RegisteredMailFolders.AsNoTracking()
            .Where(f => !f.FolderReady || f.LastError != null || f.MoveYear != null ||
                f.Document.RegistrationYear != f.Year || f.Document.RegistrationNumber != f.Number ||
                f.Document.NomenclatureCode != f.NomenclatureCode || f.Document.IsTripOrder != f.IsTripOrder ||
                f.Document.IsOrder != f.IsOrder || f.Document.IsMemo != f.IsMemo ||
                f.Document.Attachments.Any(a => a.NetworkDeletion == NetworkDeletionState.None &&
                    (a.CopiedAt == null || a.CopyError != null)))
            .Select(f => new
            {
                f.DocumentId, f.Document.Title, f.Document.RegistrationNumber, f.Document.RegistrationYear,
                f.Document.NomenclatureCode, f.Document.IsTripOrder, f.LastError, f.MoveYear, f.MoveError,
                Mismatch = f.Document.RegistrationYear != f.Year || f.Document.RegistrationNumber != f.Number ||
                    f.Document.NomenclatureCode != f.NomenclatureCode || f.Document.IsTripOrder != f.IsTripOrder ||
                    f.Document.IsOrder != f.IsOrder || f.Document.IsMemo != f.IsMemo,
                Files = f.Document.Attachments.Where(a => a.NetworkDeletion == NetworkDeletionState.None &&
                    (a.CopiedAt == null || a.CopyError != null)).Select(a => new NetworkQueueFile(a.FileName, a.CopyError)).ToArray()
            }).ToListAsync();
        var result = mail.Select(m => new NetworkQueueRow(m.DocumentId, false,
            $"№ {Registration.Display(m.NomenclatureCode, m.RegistrationNumber, m.IsTripOrder)} / {m.RegistrationYear} — {m.Title}",
            m.MoveYear is not null ? m.MoveError ?? "Повторите перенос папки из карточки документа."
                : m.Mismatch ? "Номер или раздел изменился. Подтвердите перенос папки из карточки документа." : m.LastError,
            m.MoveYear is null && !m.Mismatch, m.Files)).ToList();

        var configured = await RegisteredMailStore.ReadParent(db);
        var active = ProjectNetworkCopy.ActiveJobs(db);
        var jobs = await (from job in active
                          join folder in db.Set<ProjectNetworkFolder>() on job.OrderId equals folder.OrderId
                          join order in db.CustomerOrders on job.OrderId equals order.Id
                          select new
                          {
                              job.OrderId, order.Title, folder.Error, folder.Parent, folder.CanonicalCategory,
                              File = job.FromDocument
                                  ? db.Attachments.Where(a => a.Id == job.FileId).Select(a => a.FileName).FirstOrDefault()
                                  : db.CustomerOrderAttachments.Where(a => a.Id == job.FileId).Select(a => a.FileName).FirstOrDefault()
                          }).ToListAsync();
        foreach (var group in jobs.GroupBy(j => j.OrderId))
        {
            var folder = group.First();
            var blocked = configured.Length == 0 ? "Настройте общую папку."
                : folder.CanonicalCategory is not null && !string.Equals(folder.Parent, configured, StringComparison.OrdinalIgnoreCase)
                    ? "Настройка общей папки изменилась. Восстановите исходный путь проекта." : null;
            result.Add(new(group.Key, true, folder.Title, blocked ?? folder.Error, blocked is null,
                group.Where(j => j.File is not null).Select(j => new NetworkQueueFile(j.File!, null)).ToArray()));
        }
        return result.OrderBy(r => r.IsProject).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}
