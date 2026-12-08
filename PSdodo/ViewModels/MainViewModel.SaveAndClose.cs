using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PsExporter.Services;

namespace PsExporter.ViewModels;

public partial class MainViewModel
{
    private enum SaveAndCloseOutcome
    {
        Succeeded,
        Failed,
        Cancelled
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveAndCloseHint))]
    private bool _saveAndCloseAfterExport;
    private bool _isSavingExportDocument;

    public string SaveAndCloseHint =>
        (SaveAndCloseAfterExport ? "已开启。" : "已关闭。")
        + "导出成功后，将原文档保存到已有的本地文件并关闭。未保存或云端文档会保持打开。";

    partial void OnSaveAndCloseAfterExportChanged(bool value) => SaveBehaviorSettings();

    [RelayCommand(CanExecute = nameof(CanChangeMode))]
    private void ToggleSaveAndCloseAfterExport()
    {
        if (CanChangeMode) SaveAndCloseAfterExport = !SaveAndCloseAfterExport;
    }

    [RelayCommand(CanExecute = nameof(CanChangeMode))]
    private void SetSaveAndCloseAfterExport(object? value)
    {
        if (CanChangeMode) SaveAndCloseAfterExport = ParseBooleanCommandParameter(value);
    }

    private static bool FileExistsWithNetworkRetry(string path, CancellationToken ct)
    {
        if (File.Exists(path)) return true;
        if (!ExportService.IsNetworkPath(path)) return false;
        if (ct.CanBeCanceled)
        {
            if (ct.WaitHandle.WaitOne(250)) ct.ThrowIfCancellationRequested();
        }
        else
        {
            Thread.Sleep(250);
        }
        return File.Exists(path);
    }

    private async Task<SaveAndCloseOutcome> SaveAndCloseExportedDocumentAsync(string receipt, int processId, CancellationToken ct)
    {
        var completedStatus = ExportStatusText;
        string? path = null;
        try
        {
            using var json = JsonDocument.Parse(receipt);
            if (!json.RootElement.TryGetProperty("sourceDocument", out var source)
                || source.ValueKind != JsonValueKind.Object
                || !source.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out var documentId) || documentId <= 0)
                throw new IOException("无法确认原导出文档");
            path = source.TryGetProperty("path", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                throw new IOException("原文档没有可用的本地保存路径");

            _isSavingExportDocument = true;
            RefreshCanExecute();
            ExportStatusText = "图片已导出，正在保存并关闭原文档…";

            var exists = ExportService.IsNetworkPath(path)
                ? await Task.Run(() => FileExistsWithNetworkRetry(path, ct), ct)
                : File.Exists(path);
            if (!exists)
                throw new IOException("原文档没有可用的本地保存路径");
            if (processId <= 0 || _ps.DetectProcess().ProcessId != processId)
                throw new IOException("Photoshop 实例已变化");

            var result = await _export.SaveAndCloseDocumentAsync(documentId, path, ct);
            if (!result.Success) throw result.Error ?? new IOException("Photoshop 未确认操作完成");
            AppendLog("Info", "原导出文档已保存并关闭：" + path);
            await RefreshStatusCoreAsync(silent: true, quiet: true);
            ExportStatusText = completedStatus + "。原文档已保存并关闭。";
            return SaveAndCloseOutcome.Succeeded;
        }
        catch (OperationCanceledException)
        {
            ExportStatusText = completedStatus + "。已停止等待保存并关闭，Photoshop 可能仍在后台处理。";
            AppendLog("Warn", "已停止等待原文档保存并关闭；Photoshop 可能仍在继续保存：" + (path ?? ""));
            return SaveAndCloseOutcome.Cancelled;
        }
        catch (Exception error)
        {
            var reason = error is JsonException ? "无法确认原导出文档" : error.Message;
            ExportStatusText = completedStatus + "。保存并关闭未完成：" + reason;
            AppendLog("Warn", "保存并关闭未完成：" + error);
            return SaveAndCloseOutcome.Failed;
        }
    }
}
