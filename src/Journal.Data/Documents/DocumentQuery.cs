using Journal.Contracts;

namespace Journal.Data;

public static class DocumentQuery
{
    internal sealed class CopyState
    {
        public required Document Document { get; init; }
        public required string State { get; init; }
    }

    internal static IQueryable<CopyState> CopyStates(IQueryable<Document> documents) =>
        documents.Select(d => new CopyState
        {
            Document = d,
            State = d.CopyFolder == null ? "unconfirmed" :
                d.CopyFolder.IsTripOrder != d.IsTripOrder || d.CopyFolder.IsOrder != d.IsOrder || d.CopyFolder.IsMemo != d.IsMemo ||
                d.CopyFolder.Year != d.RegistrationYear || d.CopyFolder.Number != d.RegistrationNumber ||
                d.CopyFolder.NomenclatureCode != d.NomenclatureCode || d.CopyFolder.MoveYear.HasValue ||
                !d.CopyFolder.FolderReady || d.CopyFolder.LastError != null ||
                d.Attachments.Any(a => a.NetworkDeletion != NetworkDeletionState.None || a.CopiedAt == null || a.CopyError != null)
                    ? "attention" : "completed"
        });

    public static IOrderedQueryable<Document> Build(IQueryable<Document> documents, DocumentFilter f)
    {
        if (Rules.Validate(f) is { } error) throw new ApiError(400, error);
        var q = documents.Where(d => d.IsOutgoing == f.IsOutgoing && d.IsMemo == f.IsMemo && d.IsOrder == f.IsOrder && d.IsTripOrder == f.IsTripOrder);
        if (!string.IsNullOrWhiteSpace(f.Developer))
        {
            var text = f.Developer.Trim().ToLowerInvariant();
            q = q.Where(d => (d.DeveloperId.HasValue ? d.DeveloperEmployee!.FullName : d.Developer).ToLower().Contains(text));
        }
        if (!string.IsNullOrEmpty(f.MemoType)) q = q.Where(d => d.MemoType == f.MemoType);
        if (f.AuthorId.HasValue) q = q.Where(d => d.AuthorId == f.AuthorId);
        if (f.AmountKopecks.HasValue) q = q.Where(d => d.AmountKopecks == f.AmountKopecks);
        if (!string.IsNullOrWhiteSpace(f.TransferredTo))
        {
            var text = f.TransferredTo.Trim().ToLowerInvariant();
            q = q.Where(d => (d.TransferredToId.HasValue ? d.TransferredToEmployee!.FullName : d.TransferredTo).ToLower().Contains(text));
        }
        if (!string.IsNullOrWhiteSpace(f.PaymentRecipient))
        {
            var text = f.PaymentRecipient.Trim().ToLowerInvariant();
            q = q.Where(d => d.PaymentRecipient.ToLower().Contains(text));
        }
        if (!string.IsNullOrEmpty(f.NomenclatureCode)) q = q.Where(d => d.NomenclatureCode == f.NomenclatureCode);
        if (f.Year.HasValue) q = q.Where(d => d.RegistrationYear == f.Year);
        if (f.Number.HasValue) q = q.Where(d => d.RegistrationNumber == f.Number);
        if (f.DateFrom.HasValue) q = q.Where(d => d.RegistrationDate >= f.DateFrom);
        if (f.DateTo.HasValue) q = q.Where(d => d.RegistrationDate <= f.DateTo);
        if (f.IncomingFrom.HasValue) q = q.Where(d => d.IncomingDate >= f.IncomingFrom);
        if (f.IncomingTo.HasValue) q = q.Where(d => d.IncomingDate <= f.IncomingTo);
        if (!string.IsNullOrWhiteSpace(f.IncomingNumber))
        {
            var text = f.IncomingNumber.Trim().ToLowerInvariant();
            q = q.Where(d => d.IncomingNumber.ToLower().Contains(text));
        }
        if (!string.IsNullOrWhiteSpace(f.Sender))
        {
            var text = f.Sender.Trim().ToLowerInvariant();
            q = q.Where(d => d.Sender.ToLower().Contains(text));
        }
        if (!string.IsNullOrWhiteSpace(f.Title))
        {
            var text = f.Title.Trim().ToLowerInvariant();
            q = q.Where(d => d.Title.ToLower().Contains(text));
        }
        if (!string.IsNullOrWhiteSpace(f.Recipient))
        {
            var text = f.Recipient.Trim().ToLowerInvariant();
            q = q.Where(d => d.Recipient.ToLower().Contains(text));
        }
        if (!string.IsNullOrWhiteSpace(f.Executor))
        {
            var text = f.Executor.Trim().ToLowerInvariant();
            q = q.Where(d => d.Executor.ToLower().Contains(text));
        }
        if (!string.IsNullOrWhiteSpace(f.Content))
        {
            var text = f.Content.Trim().ToLowerInvariant();
            q = q.Where(d => d.Content.ToLower().Contains(text));
        }
        if (!f.IsTripOrder && !string.IsNullOrWhiteSpace(f.Text))
        {
            var text = f.Text.Trim().ToLowerInvariant();
            q = f.IsOrder
                ? q.Where(d => (d.Title + " " + (d.DeveloperId.HasValue ? d.DeveloperEmployee!.FullName : d.Developer) + " " + d.RegistrationNumber).ToLower().Contains(text))
                : f.IsMemo
                ? q.Where(d => (d.Title + " " + d.PaymentRecipient + " " + d.Author!.FullName + " " +
                    (d.TransferredToId.HasValue ? d.TransferredToEmployee!.FullName : d.TransferredTo) + " " + d.RegistrationNumber).ToLower().Contains(text))
                : f.IsOutgoing
                ? q.Where(d => (d.Recipient + " " + d.Title + " " + d.Content + " " + d.Executor + " " + d.NomenclatureCode + "/" + d.RegistrationNumber).ToLower().Contains(text))
                : q.Where(d => (d.Sender + " " + d.Title + " " + d.Content + " " + d.IncomingNumber + " " + d.RegistrationNumber).ToLower().Contains(text));
        }
        if (!f.IsTripOrder && (f.EmployeeId.HasValue || f.TransferFrom.HasValue || f.TransferTo.HasValue))
            q = q.Where(d => d.Assignments.Any(a => (!f.EmployeeId.HasValue || a.EmployeeId == f.EmployeeId) &&
                (!f.TransferFrom.HasValue || a.TransferDate >= f.TransferFrom) && (!f.TransferTo.HasValue || a.TransferDate <= f.TransferTo)));
        if (f.Archive != "all") q = q.Where(d => d.IsArchived == (f.Archive == "archived"));
        if (f.SharedCopy != "all") q = CopyStates(q).Where(s => s.State == f.SharedCopy).Select(s => s.Document);
        var sorted = f.Sort switch
        {
            "number" => f.Descending ? q.OrderByDescending(d => d.RegistrationYear).ThenByDescending(d => d.RegistrationNumber) : q.OrderBy(d => d.RegistrationYear).ThenBy(d => d.RegistrationNumber),
            "date" => f.Descending ? q.OrderByDescending(d => d.RegistrationDate) : q.OrderBy(d => d.RegistrationDate),
            "incomingDate" => f.Descending ? q.OrderBy(d => d.IncomingDate == null).ThenByDescending(d => d.IncomingDate) : q.OrderBy(d => d.IncomingDate == null).ThenBy(d => d.IncomingDate),
            "incomingNumber" => f.Descending ? q.OrderByDescending(d => d.IncomingNumber) : q.OrderBy(d => d.IncomingNumber),
            "sender" => f.Descending ? q.OrderByDescending(d => d.Sender) : q.OrderBy(d => d.Sender),
            "title" => f.Descending ? q.OrderByDescending(d => d.Title) : q.OrderBy(d => d.Title),
            "developer" => f.Descending ? q.OrderByDescending(d => d.DeveloperId.HasValue ? d.DeveloperEmployee!.FullName : d.Developer) : q.OrderBy(d => d.DeveloperId.HasValue ? d.DeveloperEmployee!.FullName : d.Developer),
            "recipient" => f.Descending ? q.OrderByDescending(d => d.Recipient) : q.OrderBy(d => d.Recipient),
            "executor" => f.Descending ? q.OrderByDescending(d => d.Executor) : q.OrderBy(d => d.Executor),
            "memoType" => f.Descending ? q.OrderByDescending(d => d.MemoType) : q.OrderBy(d => d.MemoType),
            "author" => f.Descending ? q.OrderByDescending(d => d.Author!.FullName) : q.OrderBy(d => d.Author!.FullName),
            "transferredTo" => f.Descending ? q.OrderByDescending(d => d.TransferredToId.HasValue ? d.TransferredToEmployee!.FullName : d.TransferredTo) : q.OrderBy(d => d.TransferredToId.HasValue ? d.TransferredToEmployee!.FullName : d.TransferredTo),
            "paymentRecipient" => f.Descending ? q.OrderByDescending(d => d.PaymentRecipient) : q.OrderBy(d => d.PaymentRecipient),
            "amount" => f.Descending ? q.OrderByDescending(d => d.AmountKopecks) : q.OrderBy(d => d.AmountKopecks),
            _ => throw new ApiError(400, "Неизвестная сортировка.")
        };
        return f.Descending ? sorted.ThenByDescending(d => d.Id) : sorted.ThenBy(d => d.Id);
    }

    internal sealed class TripSearchRow
    {
        public Document Document { get; init; } = null!;
        public DocumentTrip? Trip { get; init; }
    }

    internal static IOrderedQueryable<TripSearchRow> TripRows(IQueryable<Document> documents, DocumentFilter f)
    {
        var q = Build(documents, f).SelectMany(d => d.Trips.DefaultIfEmpty(), (d, t) => new TripSearchRow { Document = d, Trip = t });
        if (f.EmployeeId.HasValue) q = q.Where(r => r.Trip != null && r.Trip.EmployeeId == f.EmployeeId);
        if (!string.IsNullOrWhiteSpace(f.TripEmployee))
        {
            var text = f.TripEmployee.Trim().ToLowerInvariant();
            q = q.Where(r => r.Trip != null && (r.Trip.EmployeeId.HasValue ? r.Trip.Employee!.FullName : r.Trip.FullName).ToLower().Contains(text));
        }
        // Unknown endpoints are open bounds; all trip predicates must match the same row.
        if (f.TripFrom.HasValue) q = q.Where(r => r.Trip != null && (r.Trip.To == null || r.Trip.To >= f.TripFrom));
        if (f.TripTo.HasValue) q = q.Where(r => r.Trip != null && (r.Trip.From == null || r.Trip.From <= f.TripTo));
        if (!string.IsNullOrWhiteSpace(f.TripCity))
        {
            var text = f.TripCity.Trim().ToLowerInvariant();
            q = q.Where(r => r.Trip != null && r.Trip.City.ToLower().Contains(text));
        }
        if (!string.IsNullOrWhiteSpace(f.TripOrganization))
        {
            var text = f.TripOrganization.Trim().ToLowerInvariant();
            q = q.Where(r => r.Trip != null && r.Trip.Organization.ToLower().Contains(text));
        }
        if (!string.IsNullOrWhiteSpace(f.Text))
        {
            var text = f.Text.Trim().ToLowerInvariant();
            q = q.Where(r => (r.Document.Title + " " + r.Document.RegistrationNumber + "-л").ToLower().Contains(text) ||
                r.Trip != null && ((r.Trip.EmployeeId.HasValue ? r.Trip.Employee!.FullName : r.Trip.FullName) + " " + r.Trip.City + " " +
                    r.Trip.Organization + " " + (r.Trip.From.HasValue ? r.Trip.From.Value.ToString() : "") + " " +
                    (r.Trip.To.HasValue ? r.Trip.To.Value.ToString() : "")).ToLower().Contains(text));
        }
        var sorted = f.Sort switch
        {
            "number" => f.Descending ? q.OrderByDescending(r => r.Document.RegistrationYear).ThenByDescending(r => r.Document.RegistrationNumber)
                : q.OrderBy(r => r.Document.RegistrationYear).ThenBy(r => r.Document.RegistrationNumber),
            "date" => f.Descending ? q.OrderByDescending(r => r.Document.RegistrationDate) : q.OrderBy(r => r.Document.RegistrationDate),
            "title" => f.Descending ? q.OrderByDescending(r => r.Document.Title) : q.OrderBy(r => r.Document.Title),
            _ => throw new ApiError(400, "Неизвестная сортировка приказов о командировках.")
        };
        return (f.Descending ? sorted.ThenByDescending(r => r.Document.Id) : sorted.ThenBy(r => r.Document.Id)).ThenBy(r => r.Trip!.Position);
    }
}
