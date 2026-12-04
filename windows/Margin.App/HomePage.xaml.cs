using System.IO;
using System.Windows;
using System.Windows.Controls;
using Margin.Core;
using Microsoft.Win32;

namespace MarginApp;

public partial class HomePage : UserControl
{
    private readonly MainWindow _main;
    private static CancellationTokenSource? _cts;   // a download keeps running if you look at another page

    public HomePage(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        RefreshText();
        _main.UpdateChanged += RefreshUpdate;
        RefreshUpdate();
    }

    /// Called when another page replaces this one.
    public void Detach() => _main.UpdateChanged -= RefreshUpdate;

    private void RefreshUpdate()
    {
        VersionText.Text = "Version " + UpdateService.CurrentText;
        UpdateStatusText.Text = _main.UpdateStatus;
        CheckButton.IsEnabled = !_main.UpdateBusy;
        var update = _main.Update;
        if (update is null) { UpdateCard.Visibility = Visibility.Collapsed; return; }

        var canInstall = UpdateService.IsInstalledCopy && update.InstallerUrl is not null;
        UpdateCard.Visibility = Visibility.Visible;
        UpdateTitle.Text = $"Margin {update.Version} is available";
        var notes = update.Notes.Replace("\r", "").Replace("**", "").Replace("`", "");
        if (notes.Length > 320) notes = notes[..320].TrimEnd() + "…";
        UpdateNotes.Text = notes.Length > 0 ? notes : $"You have version {UpdateService.CurrentText}.";
        UpdateButton.Content = canInstall ? "Update and restart" : "Get it from GitHub";
        UpdateButton.IsEnabled = !_main.UpdateBusy;
        UpdateProgress.Visibility = _main.UpdateBusy ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgress.Value = _main.UpdateFraction;
    }

    private async void Update_Click(object sender, RoutedEventArgs e) => await _main.InstallUpdateAsync();
    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await _main.CheckForUpdateAsync(manual: true);
    private void ReleaseNotes_Click(object sender, RoutedEventArgs e) => UpdateService.OpenPage(_main.Update?.PageUrl ?? Updater.ReleasesPage);

    private void RefreshText()
    {
        var bank = _main.Bank;
        if (bank.IsEmpty)
        {
            BankSummary.Text = "Nothing is stored yet. Download the question bank once (about 3,800 questions, around ten minutes) and everything afterwards works offline.";
            DownloadButton.Content = "Download question bank";
        }
        else
        {
            var live = bank.Questions.Count(q => q.Live);
            BankSummary.Text = $"{bank.Questions.Count:N0} questions on this PC: {bank.Count(Section.RW):N0} Reading and Writing, {bank.Count(Section.Math):N0} Math. " +
                               $"{live:N0} of them also appear on official full-length practice tests." +
                               (bank.Unusable > 0 ? $" {bank.Unusable:N0} could not be read and are left out." : "") +
                               (bank.Updated is { } u ? $" Last updated {u:MMM d, yyyy}." : "");
            DownloadButton.Content = "Check for new questions";
        }
        var busy = _cts is not null || _moving;
        DownloadButton.IsEnabled = !busy;
        ImportButton.IsEnabled = !busy;
        ExportButton.IsEnabled = !busy && !bank.IsEmpty;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        var missed = _main.MissedIds().Count(id => bank.ById.ContainsKey(id));
        MissedText.Text = missed == 0
            ? "Questions you get wrong are collected here so you can try them again."
            : $"{missed:N0} questions were wrong or blank on your last attempt. Retry up to 20 of them as a quiz.";
        MissedButton.IsEnabled = missed > 0;

        var items = _main.History.SelectMany(s => s.Modules).SelectMany(m => m.Items).ToList();
        var tests = _main.History.Count(s => s.Kind != "quiz");
        var best = _main.History.Where(s => s.TotalScore.HasValue).Select(s => s.TotalScore!.Value).DefaultIfEmpty(0).Max();
        StatsText.Text = items.Count == 0
            ? "Nothing yet. Results from quizzes and tests appear here and under History."
            : $"{items.Count:N0} questions answered across {_main.History.Count:N0} sessions, {100.0 * items.Count(i => i.Correct) / items.Count:0}% correct. " +
              $"{tests:N0} practice test{(tests == 1 ? "" : "s")} taken" + (best > 0 ? $", best estimated total {best}." : ".");
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        RefreshText();
        Progress.Visibility = ProgressText.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        ProgressText.Text = "Connecting…";
        var progress = new Progress<DownloadProgress>(p =>
        {
            Progress.IsIndeterminate = p.Total == 0;
            Progress.Value = p.Total == 0 ? 0 : (double)p.Done / p.Total;
            ProgressText.Text = p.Total == 0 ? p.Stage + "…" : $"{p.Stage}: {p.Done:N0} of {p.Total:N0}" + (p.Failed > 0 ? $" ({p.Failed:N0} to retry)" : "");
        });
        string message;
        try
        {
            var token = _cts.Token;
            var sum = await Task.Run(() => BankStore.DownloadAsync(progress, token));
            if (sum.Blocked)
                message = (sum.Added > 0 ? $"Added {sum.Added:N0} questions, then the" : "The") +
                          " question bank started refusing requests (error 403). It does this for a while when questions are downloaded quickly. " +
                          "Everything so far is kept. Wait a while, then press the button again to continue.";
            else if (sum.Added == 0 && sum.Failed == 0)
                message = "Already up to date.";
            else
                message = $"Added {sum.Added:N0} questions." + (sum.Failed > 0 ? $" {sum.Failed:N0} could not be fetched; run the download again to retry them." : "");
        }
        catch (OperationCanceledException) { message = "Stopped. What was downloaded so far is kept; start again to continue."; }
        catch (Exception ex) { message = "The download did not finish: " + ex.Message + " What was downloaded so far is kept."; }
        _cts.Dispose();
        _cts = null;
        await _main.ReloadBankAsync();
        Progress.Visibility = Visibility.Collapsed;
        ProgressText.Text = message;
        RefreshText();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    // ---- moving the bank between your own computers ----

    private bool _moving;

    private void ShowBankMessage(string text)
    {
        Progress.Visibility = Visibility.Collapsed;
        ProgressText.Visibility = Visibility.Visible;
        ProgressText.Text = text;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export question bank",
            FileName = "Margin question bank",
            DefaultExt = BankStore.ExportExtension,
            AddExtension = true,
            Filter = "Margin question bank (*.marginbank)|*.marginbank",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var path = dialog.FileName;
        _moving = true; RefreshText();
        ShowBankMessage("Exporting…");
        string message;
        try
        {
            var count = await Task.Run(() => BankStore.Export(path));
            message = $"Exported {count:N0} questions to {Path.GetFileName(path)}. Use Import in Margin on your other computer to load it.";
        }
        catch (Exception ex) { message = "Export failed: " + ex.Message; }
        _moving = false; RefreshText();
        ShowBankMessage(message);
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import question bank",
            Filter = "Margin question bank (*.marginbank;*.jsonl)|*.marginbank;*.jsonl|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var path = dialog.FileName;
        _moving = true; RefreshText();
        ShowBankMessage("Importing…");
        string message;
        try
        {
            var result = await Task.Run(() => BankStore.Import(path));
            await _main.ReloadBankAsync();
            message = result.Added == 0
                ? $"Nothing new: all {result.AlreadyHere:N0} questions in that file are already here."
                : $"Imported {result.Added:N0} questions." + (result.AlreadyHere > 0 ? $" {result.AlreadyHere:N0} were already here." : "");
            if (result.Skipped > 0) message += $" {result.Skipped:N0} lines could not be read and were skipped.";
        }
        catch (Exception ex) { message = "Import failed: " + ex.Message; }
        _moving = false; RefreshText();
        ShowBankMessage(message);
    }
    private void OpenBank_Click(object sender, RoutedEventArgs e) => _main.Navigate("bank");
    private void OpenTest_Click(object sender, RoutedEventArgs e) => _main.Navigate("test");

    private void Missed_Click(object sender, RoutedEventArgs e)
    {
        var pool = _main.MissedIds().Where(_main.Bank.ById.ContainsKey).Select(id => _main.Bank.ById[id]).ToList();
        Assembler.Shuffle(pool, new Random());
        var pick = pool.Take(20).OrderBy(q => q.Section).ThenBy(q => Catalog.DomainOrder(q.Domain)).ThenBy(q => q.Band).ToList();
        if (pick.Count > 0) _main.StartSession(TestSession.Quiz(_main.Bank, pick, timed: false, title: "Missed Questions"));
    }
}
