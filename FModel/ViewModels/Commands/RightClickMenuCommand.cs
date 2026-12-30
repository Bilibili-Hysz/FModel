using System;
using System.Collections;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.Utils;
using FModel.Framework;
using FModel.Services;
using FModel.Settings;
using FModel.Views.Resources.Controls;

namespace FModel.ViewModels.Commands;

public class RightClickMenuCommand : ViewModelCommand<ApplicationViewModel>
{
    private ThreadWorkerViewModel _threadWorkerView => ApplicationService.ThreadWorkerView;

    public RightClickMenuCommand(ApplicationViewModel contextViewModel) : base(contextViewModel) { }

    private enum EAction
    {
        Show,
        Export,
    }

    private enum EShowAssetType
    {
        None,
        JSON,
        Metadata,
        References,
        Decompile,
    }

    public override async void Execute(ApplicationViewModel contextViewModel, object parameter)
    {
        if (parameter is not object[] parameters || parameters[0] is not string trigger)
            return;

        var param = (parameters[1] as IEnumerable)?.OfType<object>().ToArray() ?? [];
        if (param.Length == 0) return;

        var folders = param.OfType<TreeItem>().ToArray();
        var containers = param.OfType<FileItem>().Where(static item => !item.IsLooseFilesContainer).ToArray();
        var assets = param
            .Select(static item => item switch
            {
                GameFile gf => gf, // Search view passes GameFile directly
                GameFileViewModel gvm => gvm.Asset,
                _ => null
            })
            .Where(static gf => gf is not null).ToArray();

        if (folders.Length == 0 && containers.Length == 0 && assets.Length == 0)
            return;

        if (trigger is "Export_Container_Output" or "Export_Container_Source" or
            "Extract_Container_Raw_Output" or "Extract_Container_Raw_Source")
        {
            if (containers.Length == 0) return;

            var isRaw = trigger is "Extract_Container_Raw_Output" or "Extract_Container_Raw_Source";
            var destination = trigger is "Export_Container_Output" or "Extract_Container_Raw_Output"
                ? FModelV3ContainerExportDestination.Output
                : FModelV3ContainerExportDestination.SourceDirectory;
            if (destination == FModelV3ContainerExportDestination.Output &&
                FModelV3ContainerIdentity.HasDuplicateBasenames(containers.Select(static item => item.ContainerPath)))
                return;
            if (destination == FModelV3ContainerExportDestination.SourceDirectory &&
                containers.Any(static item => !item.CanExportToSourceDirectory))
            {
                FModelV3ExportFeedback.ReportContainerRouteUnavailable(
                    "Source-directory export is unavailable for virtual or streamed containers. Use the Output destination instead.");
                return;
            }

            var selection = FModelV3ContainerExportRequest.Create(
                containers.Select(static item => item.ContainerPath),
                destination,
                UserSettings.Default.GameDirectory);

            await _threadWorkerView.Begin(cancellationToken =>
            {
                if (isRaw)
                {
                    contextViewModel.CUE4Parse.RunV3ContainerRawBatchAsync(
                        selection,
                        UserSettings.Default.OutputDirectory,
                        cancellationToken).GetAwaiter().GetResult();
                    return;
                }

                var runRequest = FModelV3ContainerBatchRunRequest.Create(
                    selection,
                    UserSettings.Default.OutputDirectory,
                    UserSettings.GetExportOptions());
                contextViewModel.CUE4Parse.RunV3ContainerBatchAsync(runRequest, cancellationToken).GetAwaiter().GetResult();
            });
            return;
        }
        var assetsGroups = assets.GroupBy(static gf => gf.Directory);
        var (action, showtype, bulktype) = trigger switch
        {
            "Assets_Extract_New_Tab" => (EAction.Show, EShowAssetType.JSON, EBulkType.None),
            "Assets_Show_Metadata" => (EAction.Show, EShowAssetType.Metadata, EBulkType.None),
            "Assets_Show_References" => (EAction.Show, EShowAssetType.References, EBulkType.None),
            "Assets_Decompile" => (EAction.Show, EShowAssetType.Decompile, EBulkType.Code),

            "Save_Data" => (EAction.Export, EShowAssetType.None, EBulkType.Raw),
            "Save_EmbeddedFiles" => (EAction.Export, EShowAssetType.None, EBulkType.EmbeddedFiles),
            "Save_Properties" => (EAction.Export, EShowAssetType.None, EBulkType.Properties),
            "Save_Textures" => (EAction.Export, EShowAssetType.None, EBulkType.Textures),
            "Save_Models" => (EAction.Export, EShowAssetType.None, EBulkType.Meshes),
            "Save_Worlds" => (EAction.Export, EShowAssetType.None, EBulkType.Worlds),
            "Save_Animations" => (EAction.Export, EShowAssetType.None, EBulkType.Animations),
            "Save_Audio" => (EAction.Export, EShowAssetType.None, EBulkType.Audio),
            "Save_Code" => (EAction.Export, EShowAssetType.None, EBulkType.Code),

            _ => throw new ArgumentOutOfRangeException("Unsupported asset action."),
        };

        Interlocked.Exchange(ref contextViewModel.CUE4Parse.ExportedCount, 0);
        Interlocked.Exchange(ref contextViewModel.CUE4Parse.FailedExportCount, 0);
        await _threadWorkerView.Begin(cancellationToken =>
        {
            if (action is EAction.Show)
            {
                if (showtype is EShowAssetType.References)
                    assets = [assets.FirstOrDefault()];

                Action<GameFile> entryAction = showtype switch
                {
                    EShowAssetType.JSON => entry => contextViewModel.CUE4Parse.Extract(cancellationToken, entry, true),
                    EShowAssetType.Metadata => entry => contextViewModel.CUE4Parse.ShowMetadata(entry),
                    EShowAssetType.Decompile => entry => contextViewModel.CUE4Parse.Decompile(entry),
                    EShowAssetType.References => entry => contextViewModel.CUE4Parse.FindReferences(entry),
                    _ => throw new ArgumentOutOfRangeException("Unsupported asset action type."),
                };

                foreach (var entry in assets)
                {
                    Thread.Yield();
                    cancellationToken.ThrowIfCancellationRequested();
                    entryAction(entry);
                }

                return;
            }

            var directories = ExportSessionViewModel.Instance.Options.Directories;
            var (dirType, filetype) = bulktype switch
            {
                EBulkType.Raw => (directories.RawDataDirectory, "files"),
                EBulkType.EmbeddedFiles => (directories.RawDataDirectory, "embedded files"),
                EBulkType.Properties => (directories.PropertiesDirectory, "json files"),
                EBulkType.Textures => (directories.TextureDirectory, "textures"),
                EBulkType.Meshes => (directories.ModelDirectory, "models"),
                EBulkType.Worlds => (directories.ModelDirectory, "worlds"),
                EBulkType.Animations => (directories.ModelDirectory, "animations"),
                EBulkType.Audio => (directories.AudioDirectory, "audio files"),
                EBulkType.Code => (directories.CodeDirectory, "code files"),
                _ => (null, null),
            };

            if (string.IsNullOrEmpty(dirType))
                return;

            Action<TreeItem> folderAction = bulktype switch
            {
                EBulkType.Raw => folder => contextViewModel.CUE4Parse.ExportFolder(cancellationToken, folder),
                _ => folder => contextViewModel.CUE4Parse.ExtractFolder(cancellationToken, folder, bulktype | EBulkType.Auto),
            };

            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var queuedBefore = ExportSessionViewModel.Instance.Session.TotalQueued;
                folderAction(folder);

                var path = Path.Combine(dirType, UserSettings.Default.KeepDirectoryStructure ? folder.PathAtThisPoint : folder.PathAtThisPoint.SubstringAfterLast('/')).Replace('\\', '/');
                LogExport(contextViewModel, folder.PathAtThisPoint, path, dirType, filetype, queuedBefore);
            }

            Action<GameFile, EBulkType> fileAction = bulktype switch
            {
                EBulkType.Raw => (entry, _) => contextViewModel.CUE4Parse.ExportData(entry),
                _ => (entry, bulk) => contextViewModel.CUE4Parse.Extract(cancellationToken, entry, false, bulk),
            };

            foreach (var group in assetsGroups)
            {
                var directory = group.Key;
                var list = group.ToArray();
                var update = list.Length > 1;
                var bulk = bulktype | (update ? EBulkType.Auto : EBulkType.None);
                var queuedBefore = ExportSessionViewModel.Instance.Session.TotalQueued;
                foreach (var entry in list)
                {
                    Thread.Yield();
                    cancellationToken.ThrowIfCancellationRequested();
                    fileAction(entry, bulk);
                }

                if (update)
                {
                    var path = Path.Combine(dirType, UserSettings.Default.KeepDirectoryStructure ? directory : directory.SubstringAfterLast('/')).Replace('\\', '/');
                    LogExport(contextViewModel, directory, path, dirType, filetype, queuedBefore);
                }
            }
        });

        if (action is EAction.Export)
        {
            await ExportSessionViewModel.Instance.ExportAutomaticallyAsync();
        }
    }

    private void LogExport(ApplicationViewModel contextViewModel, string directory, string path, string basePath, string fileType, int queuedBefore = 0)
    {
        var queuedDelta = ExportSessionViewModel.Instance.Session.TotalQueued - queuedBefore;
        if (contextViewModel.CUE4Parse.ExportedCount > 0)
        {
            FLogger.Append(ELog.Information, () =>
            {
                FLogger.Text($"Successfully exported {contextViewModel.CUE4Parse.ExportedCount} {fileType} from ", Constants.WHITE);
                FLogger.Link(directory, Path.Exists(path) ? path : basePath, true);
            });
        }
        else if (queuedDelta > 0)
        {
            FLogger.Append(ELog.Information, () =>
            {
                FLogger.Text($"Queued {queuedDelta} {fileType} for export from {directory}{(UserSettings.Default.ExportImmediately ? ", exporting automatically..." : "")}", Constants.WHITE, true);
            });
        }
        else if (contextViewModel.CUE4Parse.FailedExportCount == 0)
        {
            // Not an error because folder simply might not contain type of asset user is trying to save
            FLogger.Append(ELog.Warning, () =>
            {
                FLogger.Text($"Failed to find any {fileType} in {directory}", Constants.WHITE, true);
            });
        }

        if (contextViewModel.CUE4Parse.FailedExportCount > 0)
        {
            FLogger.Append(ELog.Error, () =>
            {
                FLogger.Text($"Failed to export {contextViewModel.CUE4Parse.FailedExportCount} {fileType} from {directory}", Constants.WHITE, true);
            });
        }

        Interlocked.Exchange(ref contextViewModel.CUE4Parse.ExportedCount, 0);
        Interlocked.Exchange(ref contextViewModel.CUE4Parse.FailedExportCount, 0);
    }
}
