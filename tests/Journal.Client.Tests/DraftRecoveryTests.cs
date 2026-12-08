using System.IO;
using Journal.Client;

namespace Journal.Client.Tests;

public sealed class DraftRecoveryTests
{
    private readonly string profile = ClientDatabase.CreatePrivateTestProfile();

    [Fact]
    public void Missing_draft_directory_does_not_create_storage()
    {
        Assert.Equal((null, null), DraftRecovery.OpenLatest(Path.Combine(profile, "journal.db"), profile));
        Assert.Empty(Directory.EnumerateFileSystemEntries(profile));
    }

    [Fact]
    public async Task Recovers_incomplete_fields_and_paths_without_registering_or_reattaching()
    {
        using var data = new ClientDatabase();
        using var other = new ClientDatabase();
        var source = Path.Combine(Path.GetDirectoryName(data.Journal.DatabasePath)!, "brief.txt");
        File.WriteAllText(source, "Тест");
        var vm = new DocumentEditorViewModel(data.Journal, null, []);
        await vm.RegistrationSuggestionTask;
        vm.RegistrationDate = null; vm.RegistrationNumberText = "незавершённый номер";
        vm.Content = "Несохранённый текст";
        vm.StageFile(source);
        using (var slot = DraftRecovery.Create(data.Journal.DatabasePath, profile))
        {
            slot.Write(vm.CaptureDraft(false));
            Assert.Null(DraftRecovery.OpenLatest(data.Journal.DatabasePath, profile).Slot);
            Assert.Null(DraftRecovery.OpenLatest(other.Journal.DatabasePath, profile).Slot);
        }
        File.Delete(source);
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(data.Journal.DatabasePath)!, ".documentjournal-state")));
        var (recovered, draft) = DraftRecovery.OpenLatest(data.Journal.DatabasePath, profile);
        using (recovered)
        {
            var editor = new DocumentEditorViewModel(data.Journal, null, []);
            editor.RestoreDraft(Assert.IsType<DraftState>(draft));
            await editor.RegistrationSuggestionTask;
            Assert.Null(editor.RegistrationDate);
            Assert.Equal("незавершённый номер", editor.RegistrationNumberText);
            Assert.Equal("Несохранённый текст", editor.Content);
            Assert.Equal(source, Assert.Single(editor.CaptureDraft(false).Paths));
            Assert.Empty(editor.Attachments);
            Assert.Empty((await data.Journal.Search(new())).Items);
            Assert.NotNull(recovered);
            recovered.Clear();
        }
        Assert.Null(DraftRecovery.OpenLatest(data.Journal.DatabasePath, profile).Slot);
    }

    [Fact]
    public async Task Save_can_proceed_without_a_snapshot_when_an_older_editable_copy_is_removed()
    {
        using var data = new ClientDatabase();
        var editor = new DocumentEditorViewModel(data.Journal, null, []);
        await editor.RegistrationSuggestionTask;
        using (var slot = DraftRecovery.Create(data.Journal.DatabasePath, profile))
        {
            var draft = editor.CaptureDraft(false);
            slot.Write(draft);
            Assert.False(slot.PrepareSave(draft with { Content = new string('x', 2 * 1024 * 1024) }));
        }
        Assert.Null(DraftRecovery.OpenLatest(data.Journal.DatabasePath, profile).Slot);
    }

    [Fact]
    public async Task Interrupted_save_snapshot_can_only_be_viewed()
    {
        using var data = new ClientDatabase();
        var editor = new DocumentEditorViewModel(data.Journal, null, []);
        await editor.RegistrationSuggestionTask;
        editor.Title = "Могло сохраниться";
        using (var slot = DraftRecovery.Create(data.Journal.DatabasePath, profile)) Assert.True(slot.PrepareSave(editor.CaptureDraft(false)));
        var (recovered, draft) = DraftRecovery.OpenLatest(data.Journal.DatabasePath, profile);
        using (recovered)
        {
            Assert.Throws<InvalidOperationException>(() => editor.RestoreDraft(draft!));
            var view = new DocumentEditorViewModel(data.Journal, null, [], viewOnly: true);
            view.RestoreDraft(draft!);
            Assert.Equal(editor.Title, view.Title);
            Assert.False(view.CanSave);
            Assert.False(view.IsDirty);
            await view.SaveCommand.ExecuteAsync(null);
            Assert.Empty((await data.Journal.Search(new())).Items);
        }
    }
}
