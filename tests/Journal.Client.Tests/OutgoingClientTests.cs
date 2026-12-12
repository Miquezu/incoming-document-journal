using System.IO;
using Journal.Client;
using Journal.Contracts;

namespace Journal.Client.Tests;

public class OutgoingClientTests
{
    [Fact] public async Task Outgoing_editor_saves_required_requisites_and_staged_attachment_in_the_correct_section()
    {
        using var data = new ClientDatabase();
        var vm = new DocumentEditorViewModel(data.Journal, null, [], JournalKind.Outgoing)
        {
            NomenclatureCode = "07", Recipient = "Администрация города", Executor = "Иванов Иван Иванович", Title = "О согласовании",
            RegistrationDate = new(2026, 11, 13)
        };
        var source = Path.Combine(Path.GetDirectoryName(data.Configuration["Storage:Root"])!, "Исходящий.txt");
        await File.WriteAllTextAsync(source, "Синтетический исходящий документ"); vm.StageFile(source);
        Assert.Equal(Registration.Codes, vm.NomenclatureCodes); Assert.True(vm.CanEditRegistrationDate);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.NotNull(vm.Current); Assert.False(vm.IsDirty); Assert.False(vm.CanEditRegistrationDate);
        var d = await data.Journal.GetDocument(vm.Current.Id);
        Assert.True(d.IsOutgoing); Assert.Equal("07/1", d.DisplayNumber); Assert.Contains("07/1", vm.RegistrationIdentity);
        Assert.Equal(vm.Recipient, d.Recipient); Assert.Equal(vm.Executor, d.Executor); Assert.Equal(vm.Title, d.Title);
        Assert.Equal(new DateOnly(2026, 11, 13), d.RegistrationDate); Assert.Single(d.Attachments); Assert.Empty(d.Sender);
        Assert.Empty((await data.Journal.Search(new())).Items);
        Assert.Equal(d.Id, Assert.Single((await data.Journal.Search(new() { Kind = JournalKind.Outgoing })).Items).Id);
        Assert.True(File.Exists(source));
        var reloaded = new DocumentEditorViewModel(data.Journal, d, []);
        Assert.True(reloaded.IsOutgoing); Assert.Equal("07", reloaded.NomenclatureCode);
        reloaded.Title = "Новая тема"; await reloaded.SaveCommand.ExecuteAsync(null);
        Assert.Equal("07/1", reloaded.Current!.DisplayNumber); Assert.Equal("Новая тема", (await data.Journal.GetDocument(d.Id)).Title);
    }

    [Fact] public void Outgoing_PDF_application_never_changes_registration_code_executor_or_incoming_fields()
    {
        using var data = new ClientDatabase();
        var vm = new DocumentEditorViewModel(data.Journal, null, [], JournalKind.Outgoing)
            { Recipient = "Ручной адресат", Executor = "Ручной исполнитель", Title = "Ручная тема", NomenclatureCode = "05" };
        var date = vm.RegistrationDate;
        var proposal = new PdfSuggestions("Выбранный адресат", "Выбранная тема", new(2024, 1, 1), "999");
        vm.ApplyPdfSuggestions(proposal);
        Assert.Equal("Ручной адресат", vm.Recipient); Assert.Equal("Ручная тема", vm.Title);
        vm.ApplyPdfSuggestions(proposal, replaceFilled: true);
        Assert.Equal("Выбранный адресат", vm.Recipient); Assert.Equal("Выбранная тема", vm.Title);
        Assert.Equal(date, vm.RegistrationDate); Assert.Equal("05", vm.NomenclatureCode); Assert.Equal("Ручной исполнитель", vm.Executor);
        Assert.Null(vm.IncomingDate); Assert.Empty(vm.IncomingNumber); Assert.Empty(vm.Sender); Assert.Empty(vm.Attachments);
    }

    [Fact] public async Task Section_switch_resets_drafts_selection_and_export_scope_without_leaking_incoming_filters()
    {
        using var data = new ClientDatabase();
        var incoming = await data.Journal.Save(null, new() { Title = "Входящий" });
        var outgoing = await data.Journal.Save(null, new() { Kind = JournalKind.Outgoing, NomenclatureCode = "02", Recipient = "Кому", Executor = "Исполнитель", Title = "Исходящий" });
        var vm = new MainViewModel(data.Journal); await vm.Initialize();
        Assert.False(vm.IsOutgoing); Assert.Equal(incoming.Id, Assert.Single(vm.Documents).Id);
        vm.SelectedDocument = vm.Documents[0]; vm.Sender = "Не применять"; vm.IncomingNumber = "Не применять";
        await vm.OutgoingCommand.ExecuteAsync(null);
        Assert.True(vm.IsOutgoing); Assert.True(vm.AppliedFilter!.IsOutgoing); Assert.Null(vm.SelectedDocument);
        Assert.Equal(outgoing.Id, Assert.Single(vm.Documents).Id); Assert.Empty(vm.Sender); Assert.Empty(vm.IncomingNumber);
        Assert.False(vm.HasPendingFilters); Assert.Equal("Исходящие", vm.SectionName);
        vm.Recipient = "кому"; vm.Executor = "исполнитель"; vm.NomenclatureCode = "02";
        await vm.SearchCommand.ExecuteAsync(null); Assert.Equal(outgoing.Id, Assert.Single(vm.Documents).Id);
        Assert.Contains("Код: 02", vm.AppliedFilterSummary); Assert.Contains("Кому: кому", vm.AppliedFilterSummary);
        await vm.IncomingCommand.ExecuteAsync(null);
        Assert.False(vm.AppliedFilter!.IsOutgoing); Assert.Equal(incoming.Id, Assert.Single(vm.Documents).Id);
        Assert.Empty(vm.Recipient); Assert.Empty(vm.Executor); Assert.Empty(vm.NomenclatureCode);
    }
}
