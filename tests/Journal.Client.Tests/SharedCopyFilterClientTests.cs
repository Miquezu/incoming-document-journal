using System.IO;
using System.IO.Compression;
using System.Xml.Linq;
using Journal.Client;
using Journal.Contracts;
using Journal.Data;

namespace Journal.Client.Tests;

public class SharedCopyFilterClientTests
{
    [Fact]
    public async Task Partial_network_deletion_refreshes_status_without_hiding_the_failure()
    {
        var error = new IOException("Осталась копия в проекте.");
        var deletion = Task.FromException(error);
        var refreshed = false;
        Task Refresh() { refreshed = true; return Task.CompletedTask; }
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => Ui.DeleteWithRefresh(deletion, false, Refresh)));
        Assert.False(refreshed);
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => Ui.DeleteWithRefresh(deletion, true, Refresh)));
        Assert.True(refreshed);
        var combined = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Ui.DeleteWithRefresh(deletion, true, () => throw new InvalidOperationException("Карточка изменилась.")));
        Assert.Contains(error.Message, combined.Message);
        Assert.Contains("Карточка изменилась.", combined.Message);
    }

    [Theory] [InlineData(false, false, false)] [InlineData(true, false, false)] [InlineData(false, true, false)] [InlineData(false, false, true)]
    public async Task Drafts_summary_pages_reset_and_section_switches_keep_the_applied_copy_filter(bool outgoing, bool memo, bool order)
    {
        using var data = new ClientDatabase(); var journal = data.Journal;
        await journal.SaveEmployee(null, new("Автор", true)); var staff = await journal.Employees();
        var parent = Path.Combine(Path.GetDirectoryName(journal.DatabasePath)!, "Почта");
        Directory.CreateDirectory(parent); await journal.SetRegisteredMailRoot(parent);
        var documents = new List<DocumentDetail>();
        for (var i = 0; i < 4; i++)
        {
            var d = await journal.Save(null, new() { Kind = order ? JournalKind.Order : outgoing ? JournalKind.Outgoing : memo ? JournalKind.Memo : JournalKind.Incoming, NomenclatureCode = outgoing ? "01" : "",
                MemoType = memo ? "report" : "", AuthorId = memo ? staff[0].Id : null, Title = $"Документ {i}" });
            documents.Add(d);
            if (i >= 2) Assert.Null(await journal.ConfirmSharedCopy(d.Id, d.Version, await journal.RegisteredMailRoot(d.Kind)));
        }
        await using (var input = new MemoryStream([1]))
            await new FileStore(data.Source, data.Configuration).Upload(documents[3].Id, documents[3].Version, "pending.bin", input, 1, journal.Actor, default);
        var vm = new MainViewModel(journal); await vm.Initialize();
        if (order) await vm.OrdersCommand.ExecuteAsync(null); else if (memo) await vm.MemosCommand.ExecuteAsync(null); else if (outgoing) await vm.OutgoingCommand.ExecuteAsync(null);
        Assert.Equal("all", vm.SharedCopy); Assert.Equal("all", vm.AppliedFilter!.SharedCopy);
        Assert.Equal(4, vm.Documents.Count);
        var original = vm.AppliedFilter;
        vm.SharedCopy = "unconfirmed"; vm.PageSize = 1;
        Assert.True(vm.HasPendingFilters); Assert.Equal("Фильтры", vm.FilterButtonText);
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Same(original, vm.AppliedFilter); Assert.Equal(4, vm.Documents.Count); Assert.True(vm.HasPendingFilters);
        await vm.SearchCommand.ExecuteAsync(null);
        Assert.False(vm.HasPendingFilters); Assert.Equal("unconfirmed", vm.AppliedFilter!.SharedCopy);
        Assert.Equal("Фильтры · 1", vm.FilterButtonText); Assert.Contains("Общая копия: Не подтверждена", vm.AppliedFilterSummary);
        Assert.Equal(documents[1].Id, Assert.Single(vm.Documents).Id);
        vm.SharedCopy = "completed";
        await vm.NextCommand.ExecuteAsync(null); await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.AppliedFilter.Page); Assert.Equal("unconfirmed", vm.AppliedFilter.SharedCopy);
        Assert.True(vm.HasPendingFilters); Assert.Equal(documents[0].Id, Assert.Single(vm.Documents).Id);
        var printRows = await journal.Rows(vm.AppliedFilter);
        Assert.Equal(documents.Take(2).Reverse().Select(d => d.Id), printRows.Select(d => d.Id));
        Assert.All(printRows, row => Assert.Equal($"{row.DisplayNumber} / {row.Year}", MainWindow.PrintValues(row)[0]));
        var export = Path.Combine(Path.GetDirectoryName(journal.DatabasePath)!, "applied.xlsx");
        await journal.Export(vm.AppliedFilter, export);
        using (var zip = ZipFile.OpenRead(export))
        using (var stream = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open())
        {
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            Assert.Equal(printRows.Select(d => d.Id), XDocument.Load(stream).Descendants(ns + "row").Skip(1)
                .Select(row => Guid.Parse(row.Elements(ns + "c").Last().Value)));
        }
        await vm.PreviousCommand.ExecuteAsync(null);
        Assert.Equal(1, vm.AppliedFilter.Page); Assert.Equal("unconfirmed", vm.AppliedFilter.SharedCopy);
        foreach (var state in new[] { "attention", "completed" })
        {
            vm.SharedCopy = state; await vm.SearchCommand.ExecuteAsync(null);
            Assert.Equal(state, vm.AppliedFilter.SharedCopy); Assert.Equal(1, vm.AppliedFilter.Page);
            Assert.Contains($"Общая копия: {vm.SharedCopyStates[state]}", vm.AppliedFilterSummary);
            Assert.Equal("Фильтры · 1", vm.FilterButtonText); Assert.False(vm.HasPendingFilters);
            var card = await journal.GetDocument(Assert.Single(vm.Documents).Id);
            var editor = new DocumentEditorViewModel(journal, card, staff);
            Assert.Equal(state == "attention", editor.CopyNeedsAttention);
            Assert.Equal(state == "attention", card.SharedCopy!.NeedsAttention);
            card.SharedCopy = new("share", true, 0, 1, null, null) { Deletions = 1 };
            Assert.True(editor.CopyNeedsAttention);
            Assert.False(editor.CanCopy);
            card.SharedCopy = card.SharedCopy with { LastError = "Нет доступа", FolderReady = false };
            Assert.False(editor.CanCopy);
            card.SharedCopy = card.SharedCopy with { LastError = null, FolderReady = true, Total = 2 };
            Assert.True(editor.CanCopy);
            card.SharedCopy = card.SharedCopy with { Copied = 1 };
            Assert.True(editor.CopyNeedsAttention);
            Assert.True(editor.CanCopy);
            card.SharedCopy = new("share", false, 0, 0, "Нет доступа", null);
            Assert.True(editor.CanCopy);
        }
        await vm.ResetCommand.ExecuteAsync(null);
        Assert.Equal("all", vm.SharedCopy); Assert.Equal("all", vm.AppliedFilter.SharedCopy);
        Assert.Equal("Фильтры", vm.FilterButtonText); Assert.DoesNotContain("Общая копия:", vm.AppliedFilterSummary);
        Assert.Equal(50, vm.PageSize); Assert.Equal(4, vm.Documents.Count);
        for (var i = 0; i < 4; i++)
        {
            vm.SharedCopy = "attention"; await vm.SearchCommand.ExecuteAsync(null);
            var next = vm.IsIncoming ? vm.OutgoingCommand : vm.IsOutgoing ? vm.MemosCommand : vm.IsMemo ? vm.OrdersCommand : vm.IncomingCommand;
            await next.ExecuteAsync(null);
            Assert.Equal("all", vm.SharedCopy); Assert.Equal("all", vm.AppliedFilter!.SharedCopy);
            Assert.Equal(1, vm.AppliedFilter.Page); Assert.False(vm.HasPendingFilters);
            Assert.Equal("Фильтры", vm.FilterButtonText);
        }
        original = vm.AppliedFilter; vm.SharedCopy = "unconfirmed";
        var same = vm.IsOrder ? vm.OrdersCommand : vm.IsMemo ? vm.MemosCommand : vm.IsOutgoing ? vm.OutgoingCommand : vm.IncomingCommand;
        await same.ExecuteAsync(null);
        Assert.Same(original, vm.AppliedFilter); Assert.Equal("unconfirmed", vm.SharedCopy); Assert.True(vm.HasPendingFilters);
    }
}
