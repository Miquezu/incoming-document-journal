using Journal.Contracts;

namespace Journal.Data;

internal sealed class DocumentUpload(Db source, FileStore files, RegisteredMailStore registeredMail,
    ProjectNetworkCopy projectNetwork, CancellationToken stopping)
{
    internal async Task<string?> Save(Guid id, int version, string name, Stream input, AuditActor actor)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            await SharedFolderOperation.Run(source, id, () => files.Upload(id, version, name, input, input.Length, actor, deadline.Token));
        }
        catch (OperationCanceledException ex) when (!stopping.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new TimeoutException("Время добавления файла истекло. Обновите карточку перед повтором: операция могла сохраниться.", ex); }
        string? warning;
        try { warning = await registeredMail.TryCopy(id, verifyCompleted: false, stopping); }
        catch (ApiError ex) when (ex.Status == 404) { return "Файл был сохранён, но карточка уже удалена. Общая копия не создавалась."; }
        await projectNetwork.TryDocument(id);
        return warning;
    }
}
