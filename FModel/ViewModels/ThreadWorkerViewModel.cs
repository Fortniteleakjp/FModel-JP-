using System;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.UE4.Exceptions;
using FModel.Framework;
using FModel.Services;
using FModel.Views.Resources.Controls;
using Serilog;

namespace FModel.ViewModels;

public class ThreadWorkerViewModel : ViewModel
{
    private bool _statusChangeAttempted;
    public bool StatusChangeAttempted
    {
        get => _statusChangeAttempted;
        private set => SetProperty(ref _statusChangeAttempted, value);
    }

    private bool _operationCancelled;
    public bool OperationCancelled
    {
        get => _operationCancelled;
        private set => SetProperty(ref _operationCancelled, value);
    }

    private CancellationTokenSource _currentCancellationTokenSource;
    public CancellationTokenSource CurrentCancellationTokenSource
    {
        get => _currentCancellationTokenSource;
        set
        {
            if (_currentCancellationTokenSource == value) return;
            SetProperty(ref _currentCancellationTokenSource, value);
            RaisePropertyChanged("CanBeCanceled");

            // メインキューはトークンの生存期間＝実行中としてバックグラウンド処理一覧に載せる
            if (value == null)
            {
                _backgroundJob?.Dispose();
                _backgroundJob = null;
            }
            else if (_backgroundJob == null)
            {
                _backgroundJob = BackgroundJobs.Start(
                    System.Windows.Application.Current?.TryFindResource("UI_BackgroundJobs_MainQueue") as string ?? "Main queue",
                    Cancel, () => _applicationView.Status.Label);
            }
        }
    }

    public bool CanBeCanceled => CurrentCancellationTokenSource != null;

    private BackgroundJob _backgroundJob;

    private ApplicationViewModel _applicationView => ApplicationService.ApplicationView;
    private readonly AsyncQueue<Func<CancellationToken, Task>> _jobs;

    public ThreadWorkerViewModel()
    {
        _jobs = new AsyncQueue<Func<CancellationToken, Task>>();
    }

    public Task Begin(Action<CancellationToken> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return Begin(cancellationToken => Task.Run(() => action(cancellationToken), cancellationToken));
    }

    public async Task Begin(Func<CancellationToken, Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (!_applicationView.Status.IsReady)
        {
            SignalOperationInProgress();
            return;
        }

        CurrentCancellationTokenSource ??= new CancellationTokenSource();
        _jobs.Enqueue(action);
        await ProcessQueues();
    }

    public void Cancel()
    {
        if (!CanBeCanceled)
        {
            SignalOperationInProgress();
            return;
        }

        CurrentCancellationTokenSource.Cancel();
    }

    private async Task ProcessQueues()
    {
        if (_jobs.Count > 0)
        {
            _applicationView.Status.SetStatus(EStatusKind.Loading);
            await foreach (var job in _jobs)
            {
                try
                {
                    // will end in "catch" if canceled
                    await job(CurrentCancellationTokenSource.Token);
                }
                catch (OperationCanceledException)
                {
                    _applicationView.Status.SetStatus(EStatusKind.Stopped);
                    CurrentCancellationTokenSource = null; // kill token
                    OperationCancelled = true;
                    OperationCancelled = false;
                    return;
                }
                catch (Exception e)
                {
                    _applicationView.Status.SetStatus(EStatusKind.Failed);
                    CurrentCancellationTokenSource = null; // kill token

                    Log.Error("{Exception}", e);
                    switch (e)
                    {
                        case MappingException:
                            FLogger.Append(ELog.Error, () =>
                            {
                                FLogger.Text("Package has unversioned properties but mapping file (.usmap) is missing, can't serialize. See: ", Constants.WHITE);
                                FLogger.Link("→ link ←", Constants.MAPPING_ISSUE_LINK, true);
                            });
                            break;
                        case VersionException v: // Error might be unrelated to version, but it's usually the case
                            FLogger.Append(ELog.Error, () =>
                            {
                                FLogger.Text(v.Message[..^1] + ", can't serialize. Make sure the correct UE version is configured. See: ", Constants.WHITE);
                                FLogger.Link("→ link ←", Constants.VERSION_ISSUE_LINK, true);
                            });
                            break;
                        case IoGlobalException:
                            FLogger.Append(ELog.Error, () =>
                            {
                                FLogger.Text("Unable to load IoStore package due to missing global data. Both global.utoc and global.ucas files must be present in your game directory!", Constants.WHITE, true);
                            });
                            break;
                        default:
                            FLogger.Append(e);
                            break;
                    }
                    return;
                }
            }

            _applicationView.Status.SetStatus(EStatusKind.Completed);
            CurrentCancellationTokenSource = null; // kill token
        }
    }

    public void SignalOperationInProgress()
    {
        StatusChangeAttempted = true;
        StatusChangeAttempted = false;
    }
}
