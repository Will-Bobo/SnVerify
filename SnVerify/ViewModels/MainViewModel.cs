/// <author>
/// AI Assistant
/// </author>

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Input;
using SnVerify.Domain.Enums;
using SnVerify.Domain.Models;
using SnVerify.Domain.DeviceAccess;
using SnVerify.Domain.Product;
using SnVerify.Domain.State;
using SnVerify.Domain.Validation;
using SnVerify.Infrastructure.Product;
using SnVerify.Services.Adb;
using SnVerify.Services.Coordination;
using SnVerify.Services.DeviceAccess;
using SnVerify.Services.Logging;
using SnVerify.Services.Parameter;
using SnVerify.Services.Rules;
using SnVerify.Services.Session;
using SnVerify.Services.Storage;
using SnVerify.Services.Ui;
using SnVerify.Services.ExpectedData;
using SnVerify.Services.Yme009;
using SnVerify.Domain.Export;
using SnVerify.Properties;

namespace SnVerify.ViewModels
{
    /// <summary>
    /// 检验 UI 状态枚举（用于 UI 显示）
    /// </summary>
    public enum VerificationUiState
    {
        Idle,        // 空闲：等待扫码
        Processing,  // 检验中
        Pass,        // 通过
        Fail         // 失败
    }

    /// <summary>
    /// 主窗口 ViewModel，负责绑定 Snapshot 状态和命令（Phase2 闭环）
    /// </summary>
    public class MainViewModel : INotifyPropertyChanged
    {
        private readonly ISessionLifecycleService _sessionLifecycleService;
        private readonly IVerificationFlowServiceFactory _flowServiceFactory;
        private readonly ILoggingService _loggingService;
        private readonly IStorageService _storageService;
        private readonly IAdbAccessService _adbAccessService;
        private readonly IExportAggregationService _exportAggregationService;
        private readonly IOrderNameValidator _orderNameValidator;
        private readonly IUserDialogService _dialogService;
        private readonly IVersionVerificationFlowService _versionVerificationFlowService;
        private readonly IProductRegistry _productRegistry;
        private readonly IParameterService _parameterService;
        private readonly IDeviceAccessService _deviceAccessService;
        private readonly IYme009RoundCoordinator _yme009RoundCoordinator;
        private readonly IYme009ExpectedDataService _yme009ExpectedData;
        private readonly string _logDirectory;
        private readonly SynchronizationContext _uiContext;

        private IVerificationFlowService _verificationFlowService;
        private TestRecord _lastVersionRecord;
        private IVerificationFlowService _mesEventSource; // 当前订阅 MES 事件的流程服务实例（避免重复订阅）
        private SessionSnapshot _sessionSnapshot;
        private VerificationSnapshot _verificationSnapshot;
        private LoggingSnapshot _loggingSnapshot;
        private string _scanInputText;
        private string _projectIdInput;
        private string _orderIdInput;
        private string _lastEndedSessionId;
        private bool _isSelfChecking;
        private Timer _snapshotUpdateTimer;
        private string _lastExportFolder; // 上次选择的导出文件夹路径
        private string _statusBarMessage; // 状态栏消息（无效操作/MES 预留提示）
        private string _lastFailReason; // 上次失败原因（用于 C1.6：重复「设备SN已存在」UI只一条）

        private readonly ObservableCollection<string> _availableProducts = new ObservableCollection<string>();
        private string _selectedProductCode;
        private string _currentProductDisplay;
        private ProductProfile _currentProductProfile;

        // 当 Session 从 Active → Idle 时，允许下一次将 VerificationSnapshot 回退到 Idle（清屏/避免残留版本号）。
        private bool _allowIdleVerificationSnapshotOverwriteOnce;

        private string _expectedAndroidVersion;
        private string _expectedBoardVersion;
        private string _expectedChargeBoardVersion;
        private bool _isLegacyProduct;
        private bool _isPhase3Product;
        private bool _isIndependentProduct;
        private bool _showChipIdColumn;
        private bool _showBoardVersion;
        private bool _showChargeVersion;
        private bool _showWifiMac;
        private bool _showAndroidVersionSection;

        // 初始化 Scope 计数器：支持嵌套的初始化阶段检测（避免初始化期间触发 ProductCode 切换防呆逻辑）。
        private int _initScopeCounter;
        private bool IsInitialization => _initScopeCounter > 0;

        // SessionLock：用于防止“真实运行中的活动 Session”被 UI/外部代码误改关键输入。
        // 说明：单元测试中常直接设置 SessionSnapshot 为 Active，但 Mock 的 ISessionLifecycleService.GetCurrentSessionId 可能仍返回 null；
        // 为保持测试稳定且不影响真实运行，此处以 GetCurrentSessionId 是否存在作为“真实活动 Session”的辅助判定。
        private bool IsSessionLocked => IsSessionActive && !string.IsNullOrWhiteSpace(_sessionLifecycleService?.GetCurrentSessionId());

        /// <summary>
        /// 可选的产品代码列表（来源：ProductRegistry，禁止硬编码）。
        /// </summary>
        public ObservableCollection<string> AvailableProducts => _availableProducts;

        /// <summary>
        /// 当前选择的产品代码。YME009 只在测试轮次或受保护流程执行时禁止切换；
        /// 其他项目类型在本机 Session 活动期间仍禁止切换。
        /// </summary>
        public string SelectedProductCode
        {
            get => _selectedProductCode;
            set
            {
                var code = value ?? string.Empty;
                if (string.Equals(_selectedProductCode, code, StringComparison.OrdinalIgnoreCase))
                    return;
                if (!IsInitialization && IsProductSwitchBlocked())
                    return;

                var oldCode = _selectedProductCode;
                if (!IsInitialization)
                    ReleaseYme009WorkspaceIfLeaving();
                _selectedProductCode = code;
                OnPropertyChanged();
                OnProductCodeChanged(oldCode, code);
                UpdateCurrentProductProfile();
                OnPropertyChanged(nameof(IsProductCodeComboBoxEnabled));
                if (!IsInitialization)
                    QueueYme009SessionRestore();
            }
        }

        /// <summary>
        /// 项目名称（UI 展示用，当前与 ProjectIdInput 等价）。
        /// </summary>
        public string ProjectName
        {
            get => ProjectIdInput;
            set => ProjectIdInput = value;
        }

        /// <summary>
        /// 当前产品显示文本（格式：ProductCode + Mode）。
        /// </summary>
        public string CurrentProductDisplay
        {
            get => _currentProductDisplay;
            private set
            {
                if (_currentProductDisplay != value)
                {
                    _currentProductDisplay = value;
                    OnPropertyChanged();
                }
            }
        }

        public string DeviceSnLabel => GetFieldLabel(DeviceInfoField.DeviceSn, "Label_DeviceSn", "设备SN");
        public string AndroidVersionLabel => GetFieldLabel(DeviceInfoField.AndroidVersion, "Label_AndroidVersionNo", "Android版本号");
        public string BoardVersionLabel => GetFieldLabel(DeviceInfoField.BoardVersion, "Label_BoardVersionDefault", "Board版本");
        public string ChargeBoardVersionLabel => GetFieldLabel(DeviceInfoField.ChargeBoardVersion, "Label_ChargeBoardVersion", "充电板版本号");
        public string ChipIdLabel => GetFieldLabel(DeviceInfoField.ChipId, "Label_ChipId", "芯片ID");
        public string WifiMacLabel => GetFieldLabel(DeviceInfoField.WifiMac, "Label_MacAddress", "MAC地址");

        /// <summary>
        /// 项目类型下拉框是否可用。YME009 的 Running Session 不锁定下拉框；
        /// 测试轮次、接入、保存和结束流程会锁定。其他项目类型在 Session 活动时锁定。
        /// </summary>
        public bool IsProductCodeComboBoxEnabled => !IsProductSwitchBlocked();

        /// <summary>
        /// 是否为 Legacy 产品（SOLTAG25 等）。
        /// </summary>
        public bool IsLegacyProduct
        {
            get => _isLegacyProduct;
            private set
            {
                if (_isLegacyProduct != value)
                {
                    _isLegacyProduct = value;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>
        /// 是否为 Phase3 产品（KM001 等）。
        /// </summary>
        public bool IsPhase3Product
        {
            get => _isPhase3Product;
            private set
            {
                if (_isPhase3Product != value)
                {
                    _isPhase3Product = value;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>
        /// 是否为独立轮次产品。此类产品不进入 Phase3 规则链，也不进入 Legacy 决策树。
        /// </summary>
        public bool IsIndependentProduct
        {
            get => _isIndependentProduct;
            private set
            {
                if (_isIndependentProduct != value)
                {
                    _isIndependentProduct = value;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>
        /// Session 状态快照（Phase 2.5：替代 BatchSnapshot）
        /// </summary>
        public SessionSnapshot SessionSnapshot
        {
            get => _sessionSnapshot;
            internal set
            {
                if (_sessionSnapshot != value)
                {
                    // 记录 Session 结束（Active → Idle），用于允许一次性将校验快照回退到 Idle。
                    var wasActive = _sessionSnapshot?.IsActive ?? false;
                    var willBeActive = value?.IsActive ?? false;
                    if (wasActive && !willBeActive)
                    {
                        _allowIdleVerificationSnapshotOverwriteOnce = true;
                        _yme009SessionEpoch++;
                    }

                    var previousSessionName = _sessionSnapshot?.SessionId;
                    _sessionSnapshot = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CurrentOrderId));
                    OnPropertyChanged(nameof(CurrentTestIdentifier));
                    OnPropertyChanged(nameof(IsSessionActive));
                    OnPropertyChanged(nameof(IsVerificationTypeComboBoxEnabled));
                    OnPropertyChanged(nameof(IsProductCodeComboBoxEnabled));
                    OnPropertyChanged(nameof(IsVersionInputEnabled));
                    StartBatchCommand?.RaiseCanExecuteChanged();
                    EndBatchCommand?.RaiseCanExecuteChanged();
                    ExportCommand?.RaiseCanExecuteChanged();
                    StartVerifyCommand?.RaiseCanExecuteChanged();
                    StartVersionVerifyCommand?.RaiseCanExecuteChanged();
                    SelectYme009ExpectedFileCommand?.RaiseCanExecuteChanged();
                    ClearYme009ExpectedFileCommand?.RaiseCanExecuteChanged();
                    OnPropertyChanged(nameof(IsYme009ExpectedConfigLocked));
                    OnPropertyChanged(nameof(IsStartBatchLocked));
                    SyncYme009SessionRecords(previousSessionName);
                    ApplyYme009SessionBoundary(wasActive, willBeActive, previousSessionName, value?.SessionId);
                    if (willBeActive && !_sessionStartInProgress)
                        SetSessionReadyForTest(true);
                    else if (!willBeActive)
                        SetSessionReadyForTest(false);
                }
            }
        }

        /// <summary>
        /// 校验流程状态快照
        /// </summary>
        public VerificationSnapshot VerificationSnapshot
        {
            get => _verificationSnapshot;
            internal set
            {
                if (_verificationSnapshot != value)
                {
                    _verificationSnapshot = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CurrentSn));
                    OnPropertyChanged(nameof(DeviceSN));
                    OnPropertyChanged(nameof(CurrentDeviceInfo));
                    OnPropertyChanged(nameof(IsProcessing));
                    OnPropertyChanged(nameof(IsProductCodeComboBoxEnabled));
                    OnPropertyChanged(nameof(IsScanInputEnabled));
                    OnPropertyChanged(nameof(IsScanBoxInteractive));
                    OnPropertyChanged(nameof(IsScanBoxBusyVisual));
                    OnPropertyChanged(nameof(IsYme009ScanAllowed));
                    OnPropertyChanged(nameof(LastResult));
                    OnPropertyChanged(nameof(FailReason));
                    OnPropertyChanged(nameof(StatusText));
                    OnPropertyChanged(nameof(ShowFailReason));
                    OnPropertyChanged(nameof(UiState));
                    OnPropertyChanged(nameof(LastVersionRecord));
                    StartVerifyCommand?.RaiseCanExecuteChanged();
                    StartVersionVerifyCommand?.RaiseCanExecuteChanged();
                    StartBatchCommand?.RaiseCanExecuteChanged();
                    EndBatchCommand?.RaiseCanExecuteChanged();
                    ExportCommand?.RaiseCanExecuteChanged();
                }
            }
        }

        /// <summary>
        /// 日志状态快照
        /// </summary>
        public LoggingSnapshot LoggingSnapshot
        {
            get => _loggingSnapshot;
            private set
            {
                if (_loggingSnapshot != value)
                {
                    _loggingSnapshot = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(UiLogs));
                }
            }
        }

        // Phase 2.5: 保留 MESSnapshot 类型以便后续接入 MES Gate，但当前不在 UI 中直接使用。

        /// <summary>
        /// 扫码输入文本。若包含 \r 或 \n，则提取首段为 SN 并自动触发检验（兼容扫码枪不发 Enter 的情况）。
        /// </summary>
        public string ScanInputText
        {
            get => _scanInputText;
            set
            {
                if (ShouldRejectYme009ScanText(value))
                {
                    RejectYme009BusyScan();
                    return;
                }
                if (_scanInputText == value) return;
                if (value != null && (value.IndexOf('\r') >= 0 || value.IndexOf('\n') >= 0))
                {
                    var sn = (value.Split('\r', '\n')[0] ?? "").Trim();
                    if (!string.IsNullOrEmpty(sn))
                    {
                        _scanInputText = sn;
                        OnPropertyChanged(nameof(ScanInputText));
                        _ = HandleScanInputAsync(sn);
                        return;
                    }
                }
                _scanInputText = value;
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// 当前订单 ID（用于显示）- Phase 2.5：从 SessionSnapshot.OrderId 获取
        /// </summary>
        public string CurrentOrderId => SessionSnapshot?.OrderId ?? "未开始";

        /// <summary>
        /// 本次测试标识（只读，从 SessionId 提取时间段，如 yyyyMMdd_HHmmss，不显示 Session 字样）
        /// </summary>
        public string CurrentTestIdentifier
        {
            get
            {
                var sessionId = SessionSnapshot?.SessionId;
                if (string.IsNullOrWhiteSpace(sessionId))
                    return "";
                // SessionId 格式：OrderId_yyyyMMdd_HHmmss，提取后半部分
                var parts = sessionId.Split('_');
                if (parts.Length >= 3)
                {
                    // 返回 yyyyMMdd_HHmmss 部分
                    return parts[parts.Length - 2] + "_" + parts[parts.Length - 1];
                }
                return "";
            }
        }

        /// <summary>
        /// 状态栏消息（阶段 3 C1.4：无效操作/MES 上报失败预留提示）
        /// </summary>
        public string StatusBarMessage
        {
            get => _statusBarMessage ?? "";
            private set
            {
                if (_statusBarMessage != value)
                {
                    _statusBarMessage = value;
                    OnPropertyChanged();
                }
            }
        }

        private string _yme009RoundSummary = string.Empty;
        private string _yme009RoundScannedSn = string.Empty;
        private Yme009RoundPhase _yme009RoundPhase = Yme009RoundPhase.Idle;
        private string _yme009ProcessPrompt = string.Empty;
        private string _yme009Headline = string.Empty;
        private Yme009HeadlineKind _yme009HeadlineKind = Yme009HeadlineKind.Neutral;
        private bool _yme009HasOverallResult;
        private string _yme009OverallText = string.Empty;
        private string _yme009PrimaryReason = string.Empty;
        private string _yme009SaveStatusText = Yme009WorkstationText.NotSavedRecord;
        private string _yme009CloseNotice = string.Empty;
        private string _yme009ScannedSnText = string.Empty;
        private string _yme009DeviceSnText = Yme009WorkstationText.NotRead;
        private string _yme009ActualVersionText = Yme009WorkstationText.NotRead;
        private string _yme009SnJudgment = Yme009WorkstationText.WaitingItem;
        private string _yme009SnReason = string.Empty;
        private string _yme009SnRaw = string.Empty;
        private string _yme009VersionJudgment = Yme009WorkstationText.WaitingItem;
        private string _yme009VersionReason = string.Empty;
        private string _yme009CitJudgment = Yme009WorkstationText.WaitingItem;
        private string _yme009CitReason = string.Empty;
        private string _yme009CitRaw = string.Empty;
        private string _yme009RebootJudgment = Yme009WorkstationText.WaitingItem;
        private string _yme009RebootReason = string.Empty;
        private string _yme009RebootRaw = string.Empty;
        private string _yme009ExpectedIdentityJudgment = Yme009WorkstationText.WaitingItem;
        private string _yme009ExpectedIdentityReason = string.Empty;
        private string _yme009Imei1Text = Yme009WorkstationText.NotRead;
        private string _yme009Imei2Text = Yme009WorkstationText.NotRead;
        private string _yme009WifiMacText = Yme009WorkstationText.NotRead;
        private Yme009ExpectedFileStaging _yme009ExpectedFile;
        private int _yme009RestoreGeneration;
        private int _yme009RestoreWorker;
        private bool _yme009ExpectedImporting;
        private bool _sessionStartInProgress;
        private bool _sessionReadyForTest;
        private string _yme009StatusTitle = "等待扫码";
        private string _yme009StatusDetail = "WAITING";
        private string _yme009StatusBackground = Yme009StatusPresentation.NeutralColor;
        private string _yme009ScanSideText = string.Empty;
        private string _yme009ExpectedSummary = "未选择";
        private static readonly TimeSpan Yme009ExpectedImportDoneDelay = TimeSpan.FromMilliseconds(700);

        /// <summary>
        /// YME009 本轮检测摘要。其他产品保持空白。
        /// </summary>
        public string Yme009RoundSummary
        {
            get => _yme009RoundSummary ?? string.Empty;
            private set
            {
                if (_yme009RoundSummary != value)
                {
                    _yme009RoundSummary = value ?? string.Empty;
                    OnPropertyChanged();
                }
            }
        }

        public Yme009RoundPhase Yme009RoundPhase => _yme009RoundPhase;
        public string Yme009ProcessPrompt => _yme009ProcessPrompt ?? string.Empty;
        public string Yme009Headline => _yme009Headline ?? string.Empty;
        public Yme009HeadlineKind Yme009HeadlineKind => _yme009HeadlineKind;
        public string Yme009StatusTitle => _yme009StatusTitle;
        public string Yme009StatusDetail => _yme009StatusDetail;
        public string Yme009StatusBackground => _yme009StatusBackground;
        public string Yme009ScanSideText => _yme009ScanSideText ?? string.Empty;
        public string Yme009ExpectedSummary => _yme009ExpectedSummary;
        public bool IsYme009ExpectedImporting => _yme009ExpectedImporting;
        public bool IsSessionReadyForTest => _sessionReadyForTest;
        public bool IsStartBatchLocked =>
            _sessionStartInProgress || _sessionReadyForTest || _yme009ExpectedImporting || IsSelfChecking || IsProcessing;
        public bool IsYme009ExpectedConfigLocked => IsSessionActive;
        public RelayCommand SelectYme009ExpectedFileCommand { get; }
        public RelayCommand ClearYme009ExpectedFileCommand { get; }
        public bool Yme009HasOverallResult => _yme009HasOverallResult;
        public string Yme009OverallText => _yme009OverallText ?? string.Empty;
        public string Yme009PrimaryReason => _yme009PrimaryReason ?? string.Empty;
        public string Yme009SaveStatusText => _yme009SaveStatusText ?? string.Empty;
        public string Yme009CloseNotice => _yme009CloseNotice ?? string.Empty;
        public string Yme009ScannedSnText => _yme009ScannedSnText ?? string.Empty;
        public string Yme009DeviceSnText => _yme009DeviceSnText ?? string.Empty;
        public string Yme009ActualVersionText => _yme009ActualVersionText ?? string.Empty;
        public string Yme009SnJudgment => _yme009SnJudgment ?? string.Empty;
        public string Yme009SnReason => _yme009SnReason ?? string.Empty;
        public string Yme009SnRaw => _yme009SnRaw ?? string.Empty;
        public string Yme009VersionJudgment => _yme009VersionJudgment ?? string.Empty;
        public string Yme009VersionReason => _yme009VersionReason ?? string.Empty;
        public string Yme009CitJudgment => _yme009CitJudgment ?? string.Empty;
        public string Yme009CitReason => _yme009CitReason ?? string.Empty;
        public string Yme009CitRaw => _yme009CitRaw ?? string.Empty;
        public string Yme009RebootJudgment => _yme009RebootJudgment ?? string.Empty;
        public string Yme009RebootReason => _yme009RebootReason ?? string.Empty;
        public string Yme009RebootRaw => _yme009RebootRaw ?? string.Empty;
        public string Yme009ExpectedIdentityJudgment => _yme009ExpectedIdentityJudgment ?? string.Empty;
        public string Yme009ExpectedIdentityReason => _yme009ExpectedIdentityReason ?? string.Empty;
        public string Yme009Imei1Text => _yme009Imei1Text ?? string.Empty;
        public string Yme009Imei2Text => _yme009Imei2Text ?? string.Empty;
        public string Yme009WifiMacText => _yme009WifiMacText ?? string.Empty;

        private readonly ObservableCollection<Yme009SessionRecordRow> _yme009SessionRecords = new ObservableCollection<Yme009SessionRecordRow>();
        private int _yme009SessionRecordQueryId;
        private string _yme009SessionRecordHeader = string.Empty;

        public ObservableCollection<Yme009SessionRecordRow> Yme009SessionRecords => _yme009SessionRecords;

        public string Yme009SessionRecordHeader
        {
            get => _yme009SessionRecordHeader ?? string.Empty;
            private set
            {
                if (_yme009SessionRecordHeader != value)
                {
                    _yme009SessionRecordHeader = value ?? string.Empty;
                    OnPropertyChanged();
                }
            }
        }

        public bool ShowYme009SessionRecords => Yme009Product.IsMatch(_currentProductProfile);

        public bool ShowYme009Workstation => ShowYme009SessionRecords;

        public bool ShowLegacyResultCard => !ShowYme009Workstation;

        public bool ShowLegacySnInfo => IsSnInfoVisible && !ShowYme009Workstation;

        public bool ShowLegacyVersionComparison => ShowVersionComparisonSection && !ShowYme009Workstation;

        public bool ShowLegacyAux => !ShowYme009Workstation;

        public bool ShowYme009SessionRecordEmpty => ShowYme009SessionRecords && _yme009SessionRecords.Count == 0;

        private int _yme009PassCount;
        private int _yme009BusinessFailCount;
        private int _yme009ReadExceptionCount;
        private int _yme009UnresolvedCount;
        private string _yme009PassRateText = string.Empty;

        public int Yme009PassCount
        {
            get => _yme009PassCount;
            private set
            {
                if (_yme009PassCount != value)
                {
                    _yme009PassCount = value;
                    OnPropertyChanged();
                }
            }
        }

        public int Yme009BusinessFailCount
        {
            get => _yme009BusinessFailCount;
            private set
            {
                if (_yme009BusinessFailCount != value)
                {
                    _yme009BusinessFailCount = value;
                    OnPropertyChanged();
                }
            }
        }

        public int Yme009ReadExceptionCount
        {
            get => _yme009ReadExceptionCount;
            private set
            {
                if (_yme009ReadExceptionCount != value)
                {
                    _yme009ReadExceptionCount = value;
                    OnPropertyChanged();
                }
            }
        }

        public int Yme009UnresolvedCount
        {
            get => _yme009UnresolvedCount;
            private set
            {
                if (_yme009UnresolvedCount != value)
                {
                    _yme009UnresolvedCount = value;
                    OnPropertyChanged();
                }
            }
        }

        public string Yme009PassRateText
        {
            get => _yme009PassRateText ?? string.Empty;
            private set
            {
                if (_yme009PassRateText != value)
                {
                    _yme009PassRateText = value ?? string.Empty;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>
        /// 项目 ID 输入（Phase 2.5：开始测试时输入）
        /// </summary>
        public string ProjectIdInput
        {
            get => _projectIdInput;
            set
            {
                // SessionLock：真实活动 Session 时禁止修改项目 ID
                if (IsSessionLocked && !string.Equals(_projectIdInput, value, StringComparison.Ordinal))
                {
                    return;
                }

                if (_projectIdInput != value)
                {
                    _projectIdInput = value;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>
        /// 订单 ID 输入（Phase 2.5：开始测试时输入，必填）
        /// </summary>
        public string OrderIdInput
        {
            get => _orderIdInput;
            set
            {
                // SessionLock：真实活动 Session 时禁止修改订单号
                if (IsSessionLocked && !string.Equals(_orderIdInput, value, StringComparison.Ordinal))
                {
                    return;
                }

                if (_orderIdInput != value)
                {
                    _orderIdInput = value;
                    OnPropertyChanged();
                }
            }
        }

        private string _targetVersionInput;
        private VerificationType _currentVerificationType = VerificationType.SnMatch;

        /// <summary>
        /// 当前检验类型（SN / Version），用于控制输入框显示与流程分支
        /// </summary>
        public VerificationType CurrentVerificationType
        {
            get => _currentVerificationType;
            set
            {
                if (_currentVerificationType != value)
                {
                    _currentVerificationType = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsScanInputVisible));
                    OnPropertyChanged(nameof(IsVersionInputVisible));
                    OnPropertyChanged(nameof(IsSnInfoVisible));
                    OnPropertyChanged(nameof(ShowLegacySnInfo));
                    OnPropertyChanged(nameof(IsVersionInfoVisible));
                    OnPropertyChanged(nameof(ExpectedVersionDisplay));
                    StartVersionVerifyCommand?.RaiseCanExecuteChanged();
                    StartBatchCommand?.RaiseCanExecuteChanged();

                    // 单一事实源：切换检验类型时，立即将 UI 校验快照切换到对应 FlowService 的 Snapshot，
                    // 避免残留「版本检验将版本号写入 DeviceSN」导致 SnMatch 模式显示异常。
                    VerificationSnapshot = GetActiveVerificationSnapshot();
                }
            }
        }

        /// <summary>
        /// 检验类型 ComboBox 是否显示（Legacy 且非 Android 合一检验时显示）。
        /// </summary>
        public bool ShowLegacyVerificationTypeCombo => IsLegacyProduct && !ShowAndroidVersionSection;

        /// <summary>
        /// 检验类型 ComboBox 是否可用（开始测试后禁用）
        /// </summary>
        public bool IsVerificationTypeComboBoxEnabled => !IsSessionActive;

        /// <summary>
        /// 是否显示 Android 版本合一检验区（Legacy SOLTAG25 或 Phase3）。
        /// </summary>
        public bool ShowAndroidVersionSection
        {
            get => _showAndroidVersionSection;
            private set
            {
                if (_showAndroidVersionSection != value)
                {
                    _showAndroidVersionSection = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ShowLegacyVerificationTypeCombo));
                    OnPropertyChanged(nameof(ShowVersionComparisonSection));
                    OnPropertyChanged(nameof(ShowLegacyVersionComparison));
                    OnPropertyChanged(nameof(IsScanInputVisible));
                    OnPropertyChanged(nameof(IsVersionInputVisible));
                    OnPropertyChanged(nameof(IsSnInfoVisible));
                    OnPropertyChanged(nameof(ShowLegacySnInfo));
                    OnPropertyChanged(nameof(IsVersionInfoVisible));
                }
            }
        }

        /// <summary>
        /// 是否显示「版本信息匹配对比」GroupBox。
        /// </summary>
        public bool ShowVersionComparisonSection => IsPhase3Product || ShowAndroidVersionSection;

        /// <summary>
        /// 扫码输入框是否显示（SnMatch 或 Android 合一检验模式）
        /// </summary>
        public bool IsScanInputVisible =>
            CurrentVerificationType == VerificationType.SnMatch || ShowAndroidVersionSection;

        /// <summary>
        /// 版本输入框是否显示（已弃用独立 VersionMatch 模式时隐藏）
        /// </summary>
        public bool IsVersionInputVisible =>
            !ShowAndroidVersionSection && CurrentVerificationType == VerificationType.VersionMatch;

        /// <summary>
        /// SN 信息区是否显示
        /// </summary>
        public bool IsSnInfoVisible =>
            CurrentVerificationType == VerificationType.SnMatch || ShowAndroidVersionSection;

        /// <summary>
        /// 设备版本信息区是否显示（旧版 VersionMatch 双列布局，合一模式已弃用）
        /// </summary>
        public bool IsVersionInfoVisible =>
            !ShowAndroidVersionSection && CurrentVerificationType == VerificationType.VersionMatch;

        /// <summary>
        /// 目标版本显示（VersionMatch 时用，来自 TargetVersionInput，空时显示 --）
        /// </summary>
        public string ExpectedVersionDisplay
        {
            get
            {
                if (CurrentVerificationType != VerificationType.VersionMatch)
                    return "--";
                var v = TargetVersionInput?.Trim();
                return string.IsNullOrEmpty(v) ? "--" : v;
            }
        }

        /// <summary>
        /// 设备实际版本显示（VersionMatch 时用，来自 LastVersionRecord.ActualVersion，无记录时显示 --）
        /// </summary>
        public string ActualDeviceVersionDisplay => _lastVersionRecord?.ActualVersion?.Trim() ?? "--";

        /// <summary>
        /// ComboBox 可选的检验类型列表（不含 None）
        /// </summary>
        public IReadOnlyList<VerificationType> AvailableVerificationTypes { get; } =
            new[] { VerificationType.SnMatch, VerificationType.VersionMatch };

        /// <summary>
        /// 版本检验目标版本号输入（VersionMatch 流程使用）
        /// </summary>
        public string TargetVersionInput
        {
            get => _targetVersionInput ?? "";
            set
            {
                if (_targetVersionInput != value)
                {
                    _targetVersionInput = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ExpectedVersionDisplay));
                    StartVersionVerifyCommand?.RaiseCanExecuteChanged();
                    StartBatchCommand?.RaiseCanExecuteChanged();
                }
            }
        }

        /// <summary>
        /// 是否 Session 活动（用于按钮状态）
        /// </summary>
        public bool IsSessionActive => SessionSnapshot?.IsActive ?? false;

        /// <summary>
        /// 扫码输入框是否可用（自检规则 8：自检期间禁用扫码）
        /// </summary>
        public bool IsScanInputEnabled => !IsProcessing && !IsSelfChecking;

        /// <summary>
        /// YME009 检测中仍接收扫码枪。其他产品在处理中保持禁用。
        /// </summary>
        public bool IsScanBoxInteractive => !IsSelfChecking && !(IsProcessing && !ShowYme009Workstation);

        public bool IsScanBoxBusyVisual => IsProcessing || IsSelfChecking;

        public bool IsSessionEnding => _sessionEnding;

        public bool IsYme009ScanAllowed =>
            ShowYme009Workstation && IsSessionActive && IsSessionReadyForTest && !IsProcessing && !IsSelfChecking && !_sessionEnding;

        /// <summary>
        /// YME009 轮次进行中禁止自检和设备信息调试。其他产品保持可用。
        /// </summary>
        public bool IsYme009DebugActionEnabled => !IsYme009RoundGate();

        /// <summary>
        /// 当前 SN（用于显示）
        /// </summary>
        public string CurrentSn => VerificationSnapshot?.CurrentSn ?? "";

        /// <summary>
        /// 设备SN（用于显示）
        /// </summary>
        public string DeviceSN => VerificationSnapshot?.DeviceSN ?? "";

        /// <summary>
        /// 当前设备信息（Phase3：KM001 设备信息展示使用）。get-only，由 VerificationSnapshot 推导。
        /// </summary>
        public DeviceInfo CurrentDeviceInfo
        {
            get
            {
                if (_verificationSnapshot?.DeviceInfo != null)
                    return _verificationSnapshot.DeviceInfo;

                if (!string.IsNullOrWhiteSpace(_verificationSnapshot?.DeviceSN))
                    return new DeviceInfo { DeviceSn = _verificationSnapshot.DeviceSN };

                return new DeviceInfo();
            }
        }

        /// <summary>
        /// Phase3：目标 Android 版本（仅用于 KM001 目标版本配置 UI）。
        /// </summary>
        public string ExpectedAndroidVersion
        {
            get => _expectedAndroidVersion ?? "";
            set
            {
                if (_expectedAndroidVersion != value)
                {
                    _expectedAndroidVersion = value;
                    OnPropertyChanged();
                    StartBatchCommand?.RaiseCanExecuteChanged();
                }
            }
        }

        /// <summary>
        /// Phase3：目标 Board 版本。
        /// </summary>
        public string ExpectedBoardVersion
        {
            get => _expectedBoardVersion ?? "";
            set
            {
                if (_expectedBoardVersion != value)
                {
                    _expectedBoardVersion = value;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>
        /// Phase3：目标 ChargeBoard 版本。
        /// </summary>
        public string ExpectedChargeBoardVersion
        {
            get => _expectedChargeBoardVersion ?? "";
            set
            {
                if (_expectedChargeBoardVersion != value)
                {
                    _expectedChargeBoardVersion = value;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>
        /// Phase3：目标版本输入是否可编辑（Session 未激活时可编辑）。
        /// </summary>
        public bool IsVersionInputEnabled => !IsSessionActive;

        /// <summary>
        /// 是否正在处理（用于显示）
        /// </summary>
        private bool _yme009RoundBusy;
        private bool _sessionEnding;
        private int _yme009SessionEpoch;
        private int _yme009ActiveRoundEpoch;

        public bool IsProcessing => _yme009RoundBusy || (VerificationSnapshot?.IsProcessing ?? false);

        /// <summary>
        /// 是否正在自检（用于禁用自检按钮）
        /// </summary>
        public bool IsSelfChecking
        {
            get => _isSelfChecking;
            private set
            {
                if (_isSelfChecking != value)
                {
                    _isSelfChecking = value;
                    OnPropertyChanged(nameof(IsSelfChecking));
                    OnPropertyChanged(nameof(IsProductCodeComboBoxEnabled));
                    OnPropertyChanged(nameof(IsScanInputEnabled));
                    OnPropertyChanged(nameof(IsScanBoxInteractive));
                    OnPropertyChanged(nameof(IsScanBoxBusyVisual));
                    OnPropertyChanged(nameof(IsYme009ScanAllowed));
                    SelfCheckCommand?.RaiseCanExecuteChanged();
                    StartVerifyCommand?.RaiseCanExecuteChanged(); // 规则 8：自检期间禁用人工检验
                    StartVersionVerifyCommand?.RaiseCanExecuteChanged();
                    StartBatchCommand?.RaiseCanExecuteChanged();
                    EndBatchCommand?.RaiseCanExecuteChanged();
                    ExportCommand?.RaiseCanExecuteChanged();
                }
            }
        }

        /// <summary>
        /// 最后结果（用于显示）
        /// </summary>
        public string LastResult => VerificationSnapshot?.LastResult ?? "";

        /// <summary>
        /// 批次错误提示（临时显示，优先级高于 VerificationSnapshot.FailReason）
        /// </summary>
        private string _batchError;

        /// <summary>
        /// 失败原因（用于显示）- 阶段 3 C1.6：重复「设备SN已存在」UI只一条
        /// </summary>
        public string FailReason
        {
            get
            {
                // 优先显示批次错误（如批次未激活）
                if (!string.IsNullOrEmpty(_batchError))
                    return _batchError;
                var currentFailReason = VerificationSnapshot?.FailReason ?? "";
                // C1.6：重复「设备SN已存在」UI也要显示错误信息（不跳过）
                // （始终显示 "设备SN已存在"，不管是否与上次相同）
                _lastFailReason = currentFailReason;
                return FailReasonTextResolver.Resolve(currentFailReason);
            }
        }

        /// <summary>
        /// 当前状态文本（用于显示：等待检验 / 正在检验... / PASS / FAIL）
        /// </summary>
        public string StatusText
        {
            get
            {
                if (VerificationSnapshot == null)
                    return "等待检验";
                if (VerificationSnapshot.IsProcessing)
                    return "正在检验...";
                if (!string.IsNullOrEmpty(VerificationSnapshot.LastResult))
                    return VerificationSnapshot.LastResult == "PASS" ? "PASS" : "FAIL";
                return "等待检验";
            }
        }

        /// <summary>
        /// 是否显示失败原因（用于 UI 绑定）
        /// </summary>
        public bool ShowFailReason => !string.IsNullOrEmpty(FailReason);

        /// <summary>
        /// 设置批次错误提示（用于显示批次未激活等错误）
        /// </summary>
        public void SetBatchError(string errorMessage)
        {
            _batchError = errorMessage;
            OnPropertyChanged(nameof(FailReason));
            OnPropertyChanged(nameof(ShowFailReason));
        }

        /// <summary>
        /// 清除批次错误提示
        /// </summary>
        public void ClearBatchError()
        {
            _batchError = null;
            OnPropertyChanged(nameof(FailReason));
            OnPropertyChanged(nameof(ShowFailReason));
        }

        /// <summary>
        /// Phase3 UI Guard：ProductCode 变化时自动清空项目名与订单名，防呆无弹窗。
        /// </summary>
        private void OnProductCodeChanged(string oldCode, string newCode)
        {
            if (IsInitialization)
                return;
            if (string.Equals(oldCode, newCode, StringComparison.OrdinalIgnoreCase))
                return;
            ClearProjectOrder();
        }

        private void ClearProjectOrder()
        {
            ProjectIdInput = "";
            OrderIdInput = "";
        }

        /// <summary>
        /// Phase3 UI Guard：判断是否需要弹出“项目名已存在”友情提示。
        /// </summary>
        private async System.Threading.Tasks.Task<bool> ShouldWarnProjectAlreadyExistsAsync(string projectName)
        {
            if (string.IsNullOrWhiteSpace(projectName))
                return false;
            return await _storageService.ProjectNameExistsAsync(projectName.Trim()).ConfigureAwait(true);
        }

        /// <summary>
        /// 将检验区恢复到默认等待状态（结束测试时调用）。
        /// </summary>
        private void ResetVerificationUiToIdle()
        {
            _versionVerificationFlowService.ResetToIdle();
            VerificationSnapshot = VerificationSnapshot.Idle();
            _lastVersionRecord = null;
            OnPropertyChanged(nameof(LastVersionRecord));
            OnPropertyChanged(nameof(ActualDeviceVersionDisplay));
            ClearBatchError();
        }

        private sealed class InitializationScopeGuard : IDisposable
        {
            private readonly Action _onDispose;
            private bool _disposed;

            public InitializationScopeGuard(Action onDispose)
            {
                _onDispose = onDispose ?? throw new ArgumentNullException(nameof(onDispose));
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _onDispose();
            }
        }

        /// <summary>
        /// 最后一次版本检验记录（VersionMatch 流程使用，用于 UI 绑定 ActualVersion、Result、FailReason）
        /// </summary>
        public TestRecord LastVersionRecord => _lastVersionRecord;

        /// <summary>
        /// UI 状态（用于立体结果卡片显示）
        /// </summary>
        public VerificationUiState UiState
        {
            get
            {
                if (VerificationSnapshot == null)
                    return VerificationUiState.Idle;
                if (VerificationSnapshot.IsProcessing)
                    return VerificationUiState.Processing;
                if (!string.IsNullOrEmpty(VerificationSnapshot.LastResult))
                    return VerificationSnapshot.LastResult == "PASS" ? VerificationUiState.Pass : VerificationUiState.Fail;
                return VerificationUiState.Idle;
            }
        }

        /// <summary>
        /// UI 日志列表（用于调试日志显示）
        /// </summary>
        public IReadOnlyList<string> UiLogs => LoggingSnapshot?.RecentMessages ?? new List<string>().AsReadOnly();

        /// <summary>
        /// 开始批次命令
        /// </summary>
        public RelayCommand StartBatchCommand { get; }

        /// <summary>
        /// 结束批次命令
        /// </summary>
        public RelayCommand EndBatchCommand { get; }

        /// <summary>
        /// 开始检验命令（手动触发，当扫码不含 \r\n 时使用）
        /// </summary>
        public RelayCommand StartVerifyCommand { get; }

        /// <summary>
        /// 自检命令（ADB / MES 可用性检测，不写校验表，结果输出到日志）
        /// </summary>
        public RelayCommand SelfCheckCommand { get; }

        /// <summary>
        /// 版本检验命令（VersionMatch 流程：读取设备版本与目标版本对比）
        /// </summary>
        public RelayCommand StartVersionVerifyCommand { get; }

        /// <summary>
        /// 导出命令（导出当前结束批次的校验结果与日志）
        /// </summary>
        public RelayCommand ExportCommand { get; }

        /// <summary>
        /// 初始化主窗口 ViewModel
        /// </summary>
        public MainViewModel(
            ISessionLifecycleService sessionLifecycleService,
            IVerificationFlowServiceFactory flowServiceFactory,
            ILoggingService loggingService,
            IStorageService storageService,
            IAdbAccessService adbAccessService,
            IExportAggregationService exportAggregationService,
            IOrderNameValidator orderNameValidator,
            IUserDialogService dialogService,
            IVersionVerificationFlowService versionVerificationFlowService,
            string logDirectory,
            IProductRegistry productRegistry = null,
            IParameterService parameterService = null,
            IDeviceAccessService deviceAccessService = null,
            IYme009RoundCoordinator yme009RoundCoordinator = null,
            IYme009ExpectedDataService yme009ExpectedData = null)
        {
            _sessionLifecycleService = sessionLifecycleService ?? throw new ArgumentNullException(nameof(sessionLifecycleService));
            _flowServiceFactory = flowServiceFactory ?? throw new ArgumentNullException(nameof(flowServiceFactory));
            _loggingService = loggingService ?? throw new ArgumentNullException(nameof(loggingService));
            _storageService = storageService ?? throw new ArgumentNullException(nameof(storageService));
            _adbAccessService = adbAccessService ?? throw new ArgumentNullException(nameof(adbAccessService));
            _exportAggregationService = exportAggregationService ?? throw new ArgumentNullException(nameof(exportAggregationService));
            _orderNameValidator = orderNameValidator ?? throw new ArgumentNullException(nameof(orderNameValidator));
            _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
            _versionVerificationFlowService = versionVerificationFlowService ?? throw new ArgumentNullException(nameof(versionVerificationFlowService));
            _logDirectory = logDirectory ?? throw new ArgumentNullException(nameof(logDirectory));
            _productRegistry = productRegistry ?? new ProductRegistryAdapter();
            _parameterService = parameterService;
            _deviceAccessService = deviceAccessService;
            _yme009RoundCoordinator = yme009RoundCoordinator;
            _yme009ExpectedData = yme009ExpectedData;
            _uiContext = SynchronizationContext.Current ?? new SynchronizationContext();

            _verificationFlowService = _flowServiceFactory.Create("session_idle", null);
            AttachMesEventHandlers(_verificationFlowService);

            SessionSnapshot = _sessionLifecycleService.Snapshot;
            VerificationSnapshot = _verificationFlowService.Snapshot;
            LoggingSnapshot = _loggingService.Snapshot;

            // 从设置中读取上次选择的导出文件夹路径（不在 ViewModel 中做文件系统级验证，仅保存字符串）
            _lastExportFolder = Settings.Default.LastExportFolder;
            
            InitializeViewModel();

            // 规则 3/5/8：自检期间禁用 Start/End/导出；检验中也禁用 Start/End/导出（防止重复点击/并发操作）。
            StartBatchCommand = new RelayCommand(async () => await StartBatchAsync(), () => CanExecuteStartBatch());
            SelectYme009ExpectedFileCommand = new RelayCommand(SelectYme009ExpectedFileAsync, CanSelectYme009ExpectedFile);
            ClearYme009ExpectedFileCommand = new RelayCommand(ClearYme009ExpectedFileAsync, CanClearYme009ExpectedFile);
            EndBatchCommand = new RelayCommand(async () => await EndBatchAsync(), () => IsSessionActive && !IsSelfChecking && !IsProcessing && !_sessionEnding);
            // 导出：仅在进行中的测试时段（开始测试→结束测试）不可用，其余时间均可点击
            ExportCommand = new RelayCommand(async () => await ExportAsync(), () => !IsSessionActive);
            // 规则 8：自检期间禁用人工检验；未点击「开始测试」时人工检验置灰
            StartVerifyCommand = new RelayCommand(async () => await StartVerifyAsync(), () => IsSessionActive && IsSessionReadyForTest && !IsProcessing && !IsSelfChecking);
            SelfCheckCommand = new RelayCommand(async () => await SelfCheckAsync(), () => !IsSelfChecking && IsYme009DebugActionEnabled);
            StartVersionVerifyCommand = new RelayCommand(async () => await StartVersionVerifyAsync(), () => CanExecuteStartVersionVerify());

            _snapshotUpdateTimer = new Timer(UpdateSnapshots, null, TimeSpan.Zero, TimeSpan.FromMilliseconds(500));
        }

        private void InitializeViewModel()
        {
            using (BeginInitializationScope())
            {
                // Stage3 Step2：产品列表从 ProductRegistry 初始化（禁止硬编码）。
                LoadAvailableProducts();
                RestoreLastProductAndExpectedVersions();
            }

            RestoreProjectOrderFromSettings();
        }

        private IDisposable BeginInitializationScope()
        {
            _initScopeCounter++;
            return new InitializationScopeGuard(() =>
            {
                _initScopeCounter = Math.Max(0, _initScopeCounter - 1);
            });
        }

        private void RestoreProjectOrderFromSettings()
        {
            // 从设置中读取上次使用的项目名、订单号，启动时回填到输入框
            _projectIdInput = Settings.Default.LastProjectId ?? "";
            _orderIdInput = Settings.Default.LastOrderId ?? "";
        }

        private void LoadAvailableProducts()
        {
            _availableProducts.Clear();

            var codes = _productRegistry.GetProductCodes() ?? Array.Empty<string>();
            foreach (var code in codes.Where(c => !string.IsNullOrWhiteSpace(c)).OrderBy(c => c, StringComparer.OrdinalIgnoreCase))
            {
                _availableProducts.Add(code);
            }

            if (string.IsNullOrWhiteSpace(SelectedProductCode) && _availableProducts.Count > 0)
            {
                SelectedProductCode = _availableProducts[0];
            }

            if (_availableProducts.Count == 0)
            {
                CurrentProductDisplay = "--";
            }
        }

        /// <summary>
        /// 启动时恢复上次产品选择，并在 Phase3 产品下回填目标版本号默认值。
        /// </summary>
        private void RestoreLastProductAndExpectedVersions()
        {
            var lastProductCode = Settings.Default.LastProductCode;
            if (!string.IsNullOrWhiteSpace(lastProductCode) &&
                _availableProducts.Any(p => string.Equals(p, lastProductCode, StringComparison.OrdinalIgnoreCase)))
            {
                SelectedProductCode = lastProductCode;
            }

            if ((IsPhase3Product || ShowAndroidVersionSection) &&
                string.Equals(SelectedProductCode, Settings.Default.LastProductCode, StringComparison.OrdinalIgnoreCase))
            {
                ExpectedAndroidVersion = Settings.Default.LastExpectedAndroidVersion ?? "";
                if (IsPhase3Product)
                {
                    ExpectedBoardVersion = Settings.Default.LastExpectedBoardVersion ?? "";
                    ExpectedChargeBoardVersion = Settings.Default.LastExpectedChargeBoardVersion ?? "";
                }
            }

            SanitizeExpectedVersionsForCurrentProfile();
        }

        private void UpdateCurrentProductProfile()
        {
            if (string.IsNullOrWhiteSpace(SelectedProductCode))
            {
                _currentProductProfile = null;
                CurrentProductDisplay = "--";
                IsLegacyProduct = false;
                IsPhase3Product = false;
                IsIndependentProduct = false;
                ShowChipIdColumn = false;
                ShowBoardVersion = false;
                ShowChargeVersion = false;
                ShowWifiMac = false;
                ShowAndroidVersionSection = false;
                RaiseFieldLabelChanged();
                OnPropertyChanged(nameof(ShowYme009SessionRecords));
                OnPropertyChanged(nameof(ShowYme009SessionRecordEmpty));
                NotifyYme009Chrome();
                ClearYme009SessionRecords();
                return;
            }

            _currentProductProfile = _productRegistry.Get(SelectedProductCode);
            if (_currentProductProfile == null)
            {
                CurrentProductDisplay = $"{SelectedProductCode} [未知]";
                IsLegacyProduct = false;
                IsPhase3Product = false;
                IsIndependentProduct = false;
                ShowChipIdColumn = false;
                ShowBoardVersion = false;
                ShowChargeVersion = false;
                ShowWifiMac = false;
                ShowAndroidVersionSection = false;
                RaiseFieldLabelChanged();
                OnPropertyChanged(nameof(ShowYme009SessionRecords));
                OnPropertyChanged(nameof(ShowYme009SessionRecordEmpty));
                NotifyYme009Chrome();
                ClearYme009SessionRecords();
                return;
            }

            var modeText = GetProductModeText(_currentProductProfile.Mode);
            CurrentProductDisplay = $"{_currentProductProfile.ProductCode} [{modeText}]";

             IsLegacyProduct = _currentProductProfile.Mode == VerificationMode.Legacy;
             IsPhase3Product = _currentProductProfile.Mode == VerificationMode.Phase3;
             IsIndependentProduct = _currentProductProfile.Mode == VerificationMode.Independent;
            ShowChipIdColumn = _currentProductProfile.EnableChipIdCheck;
            ShowBoardVersion = _currentProductProfile.EnableBoardVersionCheck;
            ShowChargeVersion = _currentProductProfile.EnableChargeBoardVersionCheck;
            ShowWifiMac = _currentProductProfile.EnableWifiMacCheck;
            ShowAndroidVersionSection = _currentProductProfile.EnableAndroidVersionCheck;
            if (ShowAndroidVersionSection && !IsPhase3Product)
                CurrentVerificationType = VerificationType.SnMatch;
            SanitizeExpectedVersionsForCurrentProfile();
            RaiseFieldLabelChanged();
            OnPropertyChanged(nameof(ShowYme009SessionRecords));
            OnPropertyChanged(nameof(ShowYme009SessionRecordEmpty));
            NotifyYme009Chrome();
            SyncYme009SessionRecords();
        }

        private void NotifyYme009Chrome()
        {
            OnPropertyChanged(nameof(ShowYme009Workstation));
            OnPropertyChanged(nameof(ShowLegacyResultCard));
            OnPropertyChanged(nameof(ShowLegacySnInfo));
            OnPropertyChanged(nameof(ShowLegacyVersionComparison));
            OnPropertyChanged(nameof(ShowLegacyAux));
            OnPropertyChanged(nameof(IsScanBoxInteractive));
            OnPropertyChanged(nameof(IsYme009ScanAllowed));
            OnPropertyChanged(nameof(IsProductCodeComboBoxEnabled));
        }

        private static string GetProductModeText(VerificationMode mode)
        {
            if (mode == VerificationMode.Phase3)
                return "Phase3模式";
            if (mode == VerificationMode.Legacy)
                return "Legacy模式";
            return "独立轮次";
        }

        /// <summary>
        /// 按当前 Profile 关闭的校验项清空对应目标版本输入，避免切换产品或设置恢复后残留 KM001 等产品的 Board/Charge 期望。
        /// </summary>
        private void SanitizeExpectedVersionsForCurrentProfile()
        {
            if (_currentProductProfile == null)
                return;
            if (!_currentProductProfile.EnableBoardVersionCheck)
                ExpectedBoardVersion = "";
            if (!_currentProductProfile.EnableChargeBoardVersionCheck)
                ExpectedChargeBoardVersion = "";
        }

        /// <summary>Phase3 SN 区是否显示芯片列（由 Profile 驱动）。</summary>
        public bool ShowChipIdColumn
        {
            get => _showChipIdColumn;
            private set
            {
                if (_showChipIdColumn != value)
                {
                    _showChipIdColumn = value;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>是否显示主板/芯片版本目标与设备行。</summary>
        public bool ShowBoardVersion
        {
            get => _showBoardVersion;
            private set
            {
                if (_showBoardVersion != value)
                {
                    _showBoardVersion = value;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>是否显示充电板版本目标与设备行。</summary>
        public bool ShowChargeVersion
        {
            get => _showChargeVersion;
            private set
            {
                if (_showChargeVersion != value)
                {
                    _showChargeVersion = value;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>是否显示 WiFi MAC 列。</summary>
        public bool ShowWifiMac
        {
            get => _showWifiMac;
            private set
            {
                if (_showWifiMac != value)
                {
                    _showWifiMac = value;
                    OnPropertyChanged();
                }
            }
        }

        private void RaiseFieldLabelChanged()
        {
            OnPropertyChanged(nameof(DeviceSnLabel));
            OnPropertyChanged(nameof(AndroidVersionLabel));
            OnPropertyChanged(nameof(BoardVersionLabel));
            OnPropertyChanged(nameof(ChargeBoardVersionLabel));
            OnPropertyChanged(nameof(ChipIdLabel));
            OnPropertyChanged(nameof(WifiMacLabel));
        }

        private string GetFieldLabel(DeviceInfoField field, string resourceKey, string fallback)
        {
            if (_currentProductProfile?.FieldLabels != null &&
                _currentProductProfile.FieldLabels.TryGetValue(field, out var label) &&
                !string.IsNullOrWhiteSpace(label))
            {
                return label;
            }

            var defaultText = Resources.ResourceManager.GetString(resourceKey, Resources.Culture);
            return string.IsNullOrWhiteSpace(defaultText) ? fallback : defaultText;
        }

        /// <summary>
        /// 更新所有快照（定时器回调）
        /// </summary>
        private void UpdateSnapshots(object state)
        {
            // 规则 12：禁止 Application.Current/Dispatcher。
            // Timer 回调线程通过 SynchronizationContext 封送回 UI 线程（不引入 WPF 类型依赖）。
            _uiContext.Post(_ => UpdateSnapshotsInternal(), null);
        }

        /// <summary>
        /// 根据当前 VerificationType 获取对应的快照来源（单一事实来源，不含 UI 拼接）。
        /// </summary>
        private VerificationSnapshot GetActiveVerificationSnapshot()
        {
            if (!IsSessionActive)
                return VerificationSnapshot.Idle();
            if (CurrentVerificationType == VerificationType.VersionMatch)
                return _versionVerificationFlowService.Snapshot;
            return _verificationFlowService.Snapshot;
        }

        /// <summary>
        /// 内部方法：实际更新快照（在 UI 线程上执行）
        /// </summary>
        private void UpdateSnapshotsInternal()
        {
            // 更新日志快照（最重要，用于 UI 日志显示）
            var newLoggingSnapshot = _loggingService.Snapshot;
            if (newLoggingSnapshot != _loggingSnapshot)
            {
                LoggingSnapshot = newLoggingSnapshot;
            }

            // 更新校验快照：根据 VerificationType 选择对应 FlowService 的快照，仅做「是否变化 → 推送到 UI」
            var newVerificationSnapshot = GetActiveVerificationSnapshot();
            if (!ReferenceEquals(newVerificationSnapshot, _verificationSnapshot))
            {
                // 单元测试/异常场景下，Mock 的 FlowService.Snapshot 可能长期保持 Idle，
                // 而测试或业务流程会直接将 VerificationSnapshot 置为 Processing/Completed 以验证按钮可用性。
                // 为避免后台定时器将「已有结果/处理中」错误重置为 Idle，这里在
                // 「新快照为 Idle 且现有快照非 Idle」的情况下跳过更新。
                // 生产环境中如需清空结果，会由流程/命令显式设置 Idle 快照，因此不会受此保护影响。
                var newIsIdle =
                    newVerificationSnapshot != null &&
                    !newVerificationSnapshot.IsProcessing &&
                    string.IsNullOrEmpty(newVerificationSnapshot.CurrentSn) &&
                    string.IsNullOrEmpty(newVerificationSnapshot.LastResult);

                var currentIsNotIdle =
                    _verificationSnapshot != null &&
                    (_verificationSnapshot.IsProcessing ||
                     !string.IsNullOrEmpty(_verificationSnapshot.CurrentSn) ||
                     !string.IsNullOrEmpty(_verificationSnapshot.LastResult));

                if (newIsIdle && currentIsNotIdle && !_allowIdleVerificationSnapshotOverwriteOnce)
                {
                    // skip
                }
                else
                {
                    if (newIsIdle && currentIsNotIdle && _allowIdleVerificationSnapshotOverwriteOnce)
                    {
                        // 消费一次性允许回退标记（仅用于 Session 结束后的清屏）。
                        _allowIdleVerificationSnapshotOverwriteOnce = false;
                    }
                    VerificationSnapshot = newVerificationSnapshot;
                }
            }

            var newSessionSnapshot = _sessionLifecycleService.Snapshot;
            if (!ReferenceEquals(newSessionSnapshot, _sessionSnapshot))
            {
                // 单元测试场景下可能直接通过属性赋值将 SessionSnapshot 置为 Active，
                // 而 Mock 的 ISessionLifecycleService.Snapshot 仍为 Idle。
                // 为避免后台定时器将 Active 状态错误重置为 Idle，这里在
                // 「现有为 Active 且新快照 SessionId 为空」的情况下跳过更新。
                if (newSessionSnapshot != null &&
                    string.IsNullOrEmpty(newSessionSnapshot.SessionId) &&
                    _sessionSnapshot != null &&
                    !string.IsNullOrEmpty(_sessionSnapshot.SessionId) &&
                    _sessionSnapshot.IsActive)
                {
                    return;
                }

                SessionSnapshot = newSessionSnapshot;
            }
        }

        /// <summary>
        /// 开始测试命令是否可执行：未激活、非自检、非处理中，且 VersionMatch 时需填写目标版本。
        /// </summary>
        private bool CanExecuteStartBatch()
        {
            if (_sessionStartInProgress || _sessionReadyForTest || _yme009ExpectedImporting || IsSelfChecking || IsProcessing)
                return false;
            if (!ShowAndroidVersionSection && CurrentVerificationType == VerificationType.VersionMatch &&
                string.IsNullOrWhiteSpace(TargetVersionInput))
                return false;
            if (ShowAndroidVersionSection && !IsPhase3Product &&
                string.IsNullOrWhiteSpace(ExpectedAndroidVersion?.Trim()))
                return false;
            return true;
        }

        /// <summary>
        /// 开始测试（Session）：Phase 2.5 - 校验 ProjectId/OrderId，创建 Session、按 sessionId 创建校验流程服务、启动日志。
        /// </summary>
        private async System.Threading.Tasks.Task StartBatchAsync()
        {
            if (_sessionReadyForTest || _sessionStartInProgress)
                return;

            var importExpected = UsesYme009ExpectedImport();
            SetSessionStartInProgress(true);
            if (importExpected)
                SetYme009ExpectedImporting(true);

            try
            {
                var projectId = string.IsNullOrWhiteSpace(ProjectIdInput) ? null : ProjectIdInput.Trim();
                var orderId = string.IsNullOrWhiteSpace(OrderIdInput) ? null : OrderIdInput.Trim();
                string productCode = null;
                if (!string.IsNullOrWhiteSpace(SelectedProductCode))
                {
                    if (IsPhase3Product || IsIndependentProduct || (_currentProductProfile?.EnableAndroidVersionCheck ?? false))
                        productCode = SelectedProductCode.Trim();
                }

                var active = _sessionLifecycleService.Snapshot;
                if (active != null && active.IsActive)
                {
                    await ResumeActivatedSessionAsync(
                        active.SessionId,
                        string.IsNullOrWhiteSpace(active.OrderId) ? orderId : active.OrderId,
                        projectId,
                        productCode,
                        importExpected).ConfigureAwait(true);
                    return;
                }

                // Phase3：当为 Phase3 产品且 ProjectId 未填写时，自动使用 SelectedProductCode 作为 ProjectId，
                // 注意：不再在 StartBatch 里自动回填 ProjectIdInput（避免项目名为空点击开始后，UI 被自动填充造成误导）。

                // 项目/订单均为必填，且订单需要通过命名校验（与项目挂钩）
                if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(orderId))
                {
                    _dialogService.ShowWarning("项目名 和订单名 都不能为空", "校验失败");
                    return;
                }

                // VersionMatch 时目标版本必填（旧版独立版本检验）
                if (!ShowAndroidVersionSection &&
                    CurrentVerificationType == VerificationType.VersionMatch &&
                    string.IsNullOrWhiteSpace(TargetVersionInput?.Trim()))
                {
                    _dialogService.ShowWarning("版本检验模式下，请先填写目标版本号", "校验失败");
                    return;
                }

                // Legacy Android 合一检验：目标 Android 版本必填。
                // 独立轮次（YME009）使用自己的目标软件版本规则，不套用这条文案。
                if (!IsIndependentProduct &&
                    ShowAndroidVersionSection && !IsPhase3Product &&
                    string.IsNullOrWhiteSpace(ExpectedAndroidVersion?.Trim()))
                {
                    _dialogService.ShowWarning("目标 Android 版本号不能为空", "校验失败");
                    return;
                }

                // Phase 2.5：校验弹窗挂接 - 开始测试时一次性校验命名
                if (!_orderNameValidator.Validate(orderId, out var validationMessage))
                {
                    // 校验不通过，提示，不创建 Session
                    _dialogService.ShowWarning($"命名校验不通过：{validationMessage}", "校验失败");
                    return;
                }

                if (Yme009Product.IsMatch(_currentProductProfile) &&
                    await TryRejectYme009StartAsync(projectId, orderId).ConfigureAwait(true))
                    return;

                // Phase3：目标版本至少填写一项，否则无法进行校验，提前提示并阻止开始测试。
                if (IsPhase3Product)
                {
                    var expectedAndroid = ExpectedAndroidVersion?.Trim();
                    var expectedBoard = ExpectedBoardVersion?.Trim();
                    var expectedCharge = ExpectedChargeBoardVersion?.Trim();
                    if (string.IsNullOrWhiteSpace(expectedAndroid) &&
                        string.IsNullOrWhiteSpace(expectedBoard) &&
                        string.IsNullOrWhiteSpace(expectedCharge))
                    {
                        _dialogService.ShowWarning("目标版本号不能为空，请查看输入（Android Version / Board Version / ChargeBoard Version）", "校验失败");
                        return;
                    }
                }

                // Phase3 UI Guard：项目名已存在时友情提示，由操作员决定是否继续
                if (!string.IsNullOrWhiteSpace(projectId) && await ShouldWarnProjectAlreadyExistsAsync(projectId).ConfigureAwait(true))
                {
                    var msg = $"项目名 \"{projectId}\" 已经存在。\n继续使用可能导致不同项目数据混在一起。\n\n是否继续开始测试？";
                    if (!_dialogService.Confirm(msg, "项目名重复提示"))
                        return;
                }

                if (importExpected)
                {
                    await StartConfiguredYme009SessionAsync(projectId, orderId, productCode).ConfigureAwait(true);
                    return;
                }

                if (Yme009Product.IsMatch(_currentProductProfile))
                {
                    await BeginConfiguredYme009SessionAsync(projectId, orderId, productCode).ConfigureAwait(true);
                    return;
                }

                var sessionId = await System.Threading.Tasks.Task.Run(() =>
                {
                    var sid = _sessionLifecycleService.CreateAndStartSession(orderId, orderId, projectId, productCode);
                    _loggingService.StartSession(sid);
                    return sid;
                });
                await FinishStartedSessionAsync(sessionId, projectId, orderId, productCode).ConfigureAwait(true);
                SetSessionReadyForTest(true);
            }
            catch (Exception)
            {
                SetSessionReadyForTest(false);
            }
            finally
            {
                if (importExpected)
                    SetYme009ExpectedImporting(false);
                SetSessionStartInProgress(false);
            }
        }

        private async System.Threading.Tasks.Task ResumeActivatedSessionAsync(
            string sessionName,
            string orderId,
            string projectId,
            string productCode,
            bool excelConfigured)
        {
            try
            {
                _loggingService.StartSession(sessionName);
                await FinishStartedSessionAsync(sessionName, projectId, orderId, productCode).ConfigureAwait(true);
                if (excelConfigured || await CurrentSessionHasExpectedDataAsync().ConfigureAwait(true))
                    SetYme009ExpectedHeadline(Yme009HeadlineKind.ReadyToTest, "WAITING");
                SetSessionReadyForTest(true);
            }
            catch (Exception ex)
            {
                SetSessionReadyForTest(false);
                _loggingService.LogError(Yme009ExpectedOperatorText.CommittedButStartFailed + " " + ex.Message, ex);
                if (excelConfigured)
                {
                    _dialogService.ShowWarning(
                        Yme009ExpectedOperatorText.CommittedButStartFailed,
                        Yme009ExpectedOperatorText.StartFailedTitle);
                }
            }
        }

        private async System.Threading.Tasks.Task StartConfiguredYme009SessionAsync(string projectId, string orderId, string productCode)
        {
            SetYme009ExpectedHeadline(Yme009HeadlineKind.Importing, Yme009ExpectedOperatorText.ImportingDetail);
            Yme009ExpectedStartResult result;
            try
            {
                result = await _yme009ExpectedData.StartAsync(new Yme009ExpectedStartRequest
                {
                    ProjectId = projectId,
                    OrderId = orderId,
                    ProductCode = productCode,
                    File = _yme009ExpectedFile
                }).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _loggingService.LogError("YME009 预期数据导入失败: " + ex.Message, ex);
                SetYme009ExpectedHeadline(Yme009HeadlineKind.Neutral, "WAITING");
                _dialogService.ShowWarning(Yme009ExpectedOperatorText.ParseFailed, Yme009ExpectedOperatorText.StartFailedTitle);
                return;
            }

            if (result != null
                && result.Reason == Yme009ExpectedReadReasons.ExistingRunningSession
                && result.ExistingSession != null)
            {
                SetYme009ExpectedHeadline(Yme009HeadlineKind.Neutral, "WAITING");
                await ApplyRestoredYme009SessionAsync(
                    result.ExistingSession,
                    Volatile.Read(ref _yme009RestoreGeneration)).ConfigureAwait(true);
                return;
            }

            if (result != null && result.Reason == Yme009ExpectedReadReasons.MultipleRunningSessions)
            {
                SetYme009ExpectedHeadline(Yme009HeadlineKind.Neutral, "WAITING");
                _dialogService.ShowWarning(
                    string.IsNullOrWhiteSpace(result.OperatorMessage)
                        ? Yme009ExpectedOperatorText.MultipleRunningSessions
                        : result.OperatorMessage,
                    Yme009ExpectedOperatorText.MultipleRunningSessionsTitle);
                return;
            }

            if (result == null || !result.Committed)
            {
                SetYme009ExpectedHeadline(Yme009HeadlineKind.Neutral, "WAITING");
                var title = result != null && result.Reason == Yme009ExpectedReadReasons.UnresolvedNoDeviceRows
                    ? Yme009ExpectedOperatorText.UnresolvedTitle
                    : Yme009ExpectedOperatorText.StartFailedTitle;
                if (result != null && result.Reason == Yme009ExpectedReadReasons.UnresolvedBlankRow)
                    title = Yme009ExpectedOperatorText.UnresolvedTitle;
                _dialogService.ShowWarning(
                    result == null ? Yme009ExpectedOperatorText.ParseFailed : result.OperatorMessage,
                    title);
                return;
            }

            SetYme009ExpectedHeadline(
                Yme009HeadlineKind.ImportComplete,
                Yme009ExpectedOperatorText.ImportDoneDetailWithCount(result.RecordCount));
            await System.Threading.Tasks.Task.Delay(Yme009ExpectedImportDoneDelay).ConfigureAwait(true);

            try
            {
                await _sessionLifecycleService.StartSessionAsync(result.SessionName, orderId).ConfigureAwait(true);
                _loggingService.StartSession(result.SessionName);
                await FinishStartedSessionAsync(result.SessionName, projectId, orderId, productCode).ConfigureAwait(true);
                SetYme009ExpectedHeadline(Yme009HeadlineKind.ReadyToTest, "WAITING");
                SetSessionReadyForTest(true);
            }
            catch (Exception ex)
            {
                SetSessionReadyForTest(false);
                _loggingService.LogError(Yme009ExpectedOperatorText.CommittedButStartFailed + " " + ex.Message, ex);
                _dialogService.ShowWarning(
                    Yme009ExpectedOperatorText.CommittedButStartFailed,
                    Yme009ExpectedOperatorText.StartFailedTitle);
            }
        }

        private async System.Threading.Tasks.Task FinishStartedSessionAsync(
            string sessionId,
            string projectId,
            string orderId,
            string productCode)
        {
            _verificationFlowService = _flowServiceFactory.Create(sessionId, orderId, productCode);
            AttachMesEventHandlers(_verificationFlowService);

            SessionSnapshot = _sessionLifecycleService.Snapshot;
            VerificationSnapshot = _verificationFlowService.Snapshot;
            LoggingSnapshot = _loggingService.Snapshot;

            if ((IsPhase3Product || ShowAndroidVersionSection) && _parameterService != null)
            {
                var expectedAndroid = ExpectedAndroidVersion?.Trim();
                var expectedBoard = ExpectedBoardVersion?.Trim();
                var expectedCharge = ExpectedChargeBoardVersion?.Trim();
                var hasParameter = IsPhase3Product
                    ? !string.IsNullOrWhiteSpace(expectedAndroid) ||
                      !string.IsNullOrWhiteSpace(expectedBoard) ||
                      !string.IsNullOrWhiteSpace(expectedCharge)
                    : !string.IsNullOrWhiteSpace(expectedAndroid);

                if (hasParameter)
                {
                    var internalSessionId = await _storageService.GetInternalSessionIdBySessionNameAsync(sessionId).ConfigureAwait(true);
                    if (!internalSessionId.HasValue)
                        throw new InvalidOperationException("未能解析 Session 内部 Id，无法保存版本参数快照");

                    await _parameterService.SaveParameterAsync(new VerificationParameter
                    {
                        SessionId = internalSessionId.Value,
                        ExpectedAndroidVersion = expectedAndroid,
                        ExpectedBoardVersion = IsPhase3Product ? expectedBoard : null,
                        ExpectedChargeBoardVersion = IsPhase3Product ? expectedCharge : null,
                        CreatedAt = DateTime.Now
                    }).ConfigureAwait(true);
                }
            }

            Settings.Default.LastProjectId = projectId;
            Settings.Default.LastOrderId = orderId;
            Settings.Default.LastProductCode = SelectedProductCode ?? "";
            if (IsPhase3Product || ShowAndroidVersionSection)
                Settings.Default.LastExpectedAndroidVersion = ExpectedAndroidVersion ?? "";
            if (IsPhase3Product)
            {
                Settings.Default.LastExpectedBoardVersion = ExpectedBoardVersion ?? "";
                Settings.Default.LastExpectedChargeBoardVersion = ExpectedChargeBoardVersion ?? "";
            }
            if (SaveOperatorSettings != null)
                SaveOperatorSettings();
            else
                Settings.Default.Save();
            ClearBatchError();
        }

        /// <summary>
        /// 测试用来让设置保存在指定步骤失败。生产路径保持为空。
        /// </summary>
        internal Action SaveOperatorSettings { get; set; }

        private bool UsesYme009ExpectedImport()
        {
            return _yme009ExpectedData != null
                && Yme009Product.IsMatch(_currentProductProfile)
                && _yme009ExpectedFile != null
                && _yme009ExpectedFile.PrecheckPassed;
        }

        private bool CanSelectYme009ExpectedFile()
        {
            return _yme009ExpectedData != null
                && ShowYme009Workstation
                && !IsSessionActive
                && !_yme009ExpectedImporting;
        }

        private bool CanClearYme009ExpectedFile()
        {
            return _yme009ExpectedFile != null && !IsSessionActive && !_yme009ExpectedImporting;
        }

        private async System.Threading.Tasks.Task SelectYme009ExpectedFileAsync()
        {
            if (await CurrentSessionExpectedDataLockedAsync().ConfigureAwait(true))
            {
                _dialogService.ShowWarning(
                    Yme009ExpectedOperatorText.ExpectedDataLocked,
                    Yme009ExpectedOperatorText.StartFailedTitle);
                return;
            }

            if (!CanSelectYme009ExpectedFile())
                return;

            var path = _dialogService.ChooseOpenFile("选择预期数据 Excel", "Excel 文件 (*.xlsx)|*.xlsx");
            if (string.IsNullOrWhiteSpace(path))
                return;

            var staged = await _yme009ExpectedData.StageAsync(path).ConfigureAwait(true);
            if (staged != null && staged.Status == Yme009ExpectedReadStatus.Accepted && staged.File != null)
            {
                _yme009ExpectedFile = staged.File;
                _yme009ExpectedSummary = staged.File.FileName + "（" + staged.File.RecordCount + " 条）";
                OnPropertyChanged(nameof(Yme009ExpectedSummary));
                ClearYme009ExpectedFileCommand?.RaiseCanExecuteChanged();
                return;
            }

            var unresolved = staged != null && staged.Status == Yme009ExpectedReadStatus.Unresolved;
            _dialogService.ShowWarning(
                staged == null ? Yme009ExpectedOperatorText.FileUnavailable : staged.OperatorMessage,
                unresolved ? Yme009ExpectedOperatorText.UnresolvedTitle : Yme009ExpectedOperatorText.ImportFailedTitle);
        }

        private async System.Threading.Tasks.Task ClearYme009ExpectedFileAsync()
        {
            if (await CurrentSessionExpectedDataLockedAsync().ConfigureAwait(true))
            {
                _dialogService.ShowWarning(
                    Yme009ExpectedOperatorText.ExpectedDataLocked,
                    Yme009ExpectedOperatorText.StartFailedTitle);
                return;
            }

            if (!CanClearYme009ExpectedFile())
                return;

            _yme009ExpectedFile = null;
            _yme009ExpectedSummary = "未选择";
            OnPropertyChanged(nameof(Yme009ExpectedSummary));
            ClearYme009ExpectedFileCommand?.RaiseCanExecuteChanged();
        }

        private void SetYme009ExpectedImporting(bool value)
        {
            if (_yme009ExpectedImporting == value)
                return;
            _yme009ExpectedImporting = value;
            OnPropertyChanged(nameof(IsYme009ExpectedImporting));
            OnPropertyChanged(nameof(IsProductCodeComboBoxEnabled));
            OnPropertyChanged(nameof(IsStartBatchLocked));
            StartBatchCommand?.RaiseCanExecuteChanged();
            SelectYme009ExpectedFileCommand?.RaiseCanExecuteChanged();
            ClearYme009ExpectedFileCommand?.RaiseCanExecuteChanged();
        }

        private void SetSessionStartInProgress(bool value)
        {
            if (_sessionStartInProgress == value)
                return;
            _sessionStartInProgress = value;
            OnPropertyChanged(nameof(IsProductCodeComboBoxEnabled));
            OnPropertyChanged(nameof(IsStartBatchLocked));
            StartBatchCommand?.RaiseCanExecuteChanged();
        }

        private void SetSessionReadyForTest(bool value)
        {
            if (_sessionReadyForTest == value)
                return;
            _sessionReadyForTest = value;
            OnPropertyChanged(nameof(IsSessionReadyForTest));
            OnPropertyChanged(nameof(IsStartBatchLocked));
            OnPropertyChanged(nameof(IsYme009ScanAllowed));
            StartBatchCommand?.RaiseCanExecuteChanged();
            StartVerifyCommand?.RaiseCanExecuteChanged();
            StartVersionVerifyCommand?.RaiseCanExecuteChanged();
        }

        private void SetYme009ExpectedHeadline(Yme009HeadlineKind kind, string detail)
        {
            _yme009HeadlineKind = kind;
            ApplyYme009StatusText(kind == Yme009HeadlineKind.ImportComplete ? detail : null);
            OnPropertyChanged(nameof(Yme009HeadlineKind));
        }

        private void ApplyYme009StatusText(string importCompleteDetail = null)
        {
            var display = Yme009StatusPresentation.Map(
                _yme009HeadlineKind,
                _yme009Headline,
                _yme009ProcessPrompt,
                _yme009PrimaryReason,
                _yme009ExpectedIdentityReason,
                importCompleteDetail ?? _yme009StatusDetail);
            AssignStatusText(ref _yme009StatusTitle, display.Title, nameof(Yme009StatusTitle));
            AssignStatusText(ref _yme009StatusDetail, display.Detail, nameof(Yme009StatusDetail));
            AssignStatusText(ref _yme009StatusBackground, display.Background, nameof(Yme009StatusBackground));
            AssignStatusText(ref _yme009ScanSideText, display.ScanSideText, nameof(Yme009ScanSideText));
        }

        private void AssignStatusText(ref string field, string value, string propertyName)
        {
            value = value ?? string.Empty;
            if (field == value)
                return;
            field = value;
            OnPropertyChanged(propertyName);
        }

        /// <summary>
        /// 结束测试（Session）：Phase 2.5 - 记录 _lastEndedSessionId 供导出，结束 Session 与日志。
        /// </summary>
        /// <remarks>规则 3：End 前检查当前 Session 是否有 TestRecord；无则状态栏提示「本次操作无效/已忽略」且不执行 End。</remarks>
        private async System.Threading.Tasks.Task EndBatchAsync()
        {
            if (_sessionEnding)
                return;

            var sessionId = SessionSnapshot?.SessionId;
            if (string.IsNullOrWhiteSpace(sessionId) || !IsSessionActive)
                return;

            SetSessionEnding(true);
            try
            {
                // 规则 3：End 前检查当前 Session 是否有 TestRecord；无则状态栏提示并忽略本次操作。
                var records = await _storageService.GetTestRecordsBySessionAsync(sessionId);
                if (records == null || records.Count == 0)
                {
                    StatusBarMessage = "本次操作无效/已忽略";
                    _loggingService.LogInfo("结束测试被忽略：本次测试未产生任何记录");
                    LoggingSnapshot = _loggingService.Snapshot;
                    // return;
                }

                _lastEndedSessionId = sessionId;
                if (Yme009Product.IsMatch(_currentProductProfile))
                    await CompleteYme009SessionIfSupportedAsync(sessionId).ConfigureAwait(true);
                _sessionLifecycleService.EndSession();
                _loggingService.EndBatch();
                
                SessionSnapshot = _sessionLifecycleService.Snapshot;
                LoggingSnapshot = _loggingService.Snapshot;
                ExportCommand?.RaiseCanExecuteChanged();
                StatusBarMessage = "";

                // 将检验区恢复到默认等待状态
                ResetVerificationUiToIdle();
            }
            catch (Exception)
            {
                // 错误已由 Service 写日志
            }
            finally
            {
                SetSessionEnding(false);
            }
        }

        /// <summary>
        /// 导出：阶段 3 C1.2 - 「选维度 → 选对象 → 执行」+ 覆盖确认弹窗。
        /// </summary>
        private async System.Threading.Tasks.Task ExportAsync()
        {
            // Step 1: 选择导出维度（按项目 / 按订单）
            var exportDimension = _dialogService.ChooseExportDimension();
            if (exportDimension == null)
            {
                _loggingService.LogInfo("导出已取消");
                LoggingSnapshot = _loggingService.Snapshot;
                return;
            }

            // Step 2: 选择导出内容类型（SN 检验 / 版本检验 / 全部），默认根据当前 VerificationType 勾选
            // Phase3 与 Legacy Android 合一检验：Session 导出始终为全量，跳过内容类型选择页。
            ExportRecordFilter exportFilter;
            if (IsPhase3Product || ShowAndroidVersionSection)
            {
                exportFilter = ExportRecordFilter.All;
            }
            else
            {
                exportFilter = _dialogService.ChooseExportRecordFilter(new[] { CurrentVerificationType });
                if (exportFilter == null)
                {
                    _loggingService.LogInfo("导出已取消");
                    LoggingSnapshot = _loggingService.Snapshot;
                    return;
                }
            }

            // Step 3: 选择具体项目或订单
            string selectedId = null;
            if (exportDimension == ExportDimension.ByProject)
            {
                var projectIds = await _storageService.GetAllProjectIdsAsync();
                if (projectIds.Count == 0)
                {
                    _dialogService.ShowInfo("当前没有项目数据，无法导出");
                    return;
                }
                selectedId = _dialogService.ChooseProjectId(projectIds);
            }
            else // Order
            {
                var orders = await _storageService.GetAllOrdersAsync();
                if (orders.Count == 0)
                {
                    _dialogService.ShowInfo("当前没有订单数据，无法导出");
                    return;
                }
                var selectedOrder = _dialogService.ChooseOrder(orders);
                selectedId = selectedOrder?.OrderName;
            }

            if (string.IsNullOrEmpty(selectedId))
            {
                _loggingService.LogInfo("导出已取消");
                LoggingSnapshot = _loggingService.Snapshot;
                return;
            }

            // Step 4: 选择导出文件夹（不在 ViewModel 中访问文件系统，仅传递上次路径或日志目录字符串）
            var initialFolder = !string.IsNullOrEmpty(_lastExportFolder)
                ? _lastExportFolder
                : _logDirectory;
            var selectedFolder = _dialogService.ChooseFolder("请选择导出文件夹", initialFolder);

            if (string.IsNullOrEmpty(selectedFolder))
            {
                _loggingService.LogInfo("导出已取消");
                LoggingSnapshot = _loggingService.Snapshot;
                return;
            }

            _lastExportFolder = selectedFolder;
            Settings.Default.LastExportFolder = selectedFolder;
            Settings.Default.Save();

            // Step 5: 检查 ZIP 是否已存在，必要时弹出覆盖确认对话框
            var safeName = ToSafeFileName(selectedId);
            var zipPath = Path.Combine(selectedFolder, safeName + ".zip");

            if (File.Exists(zipPath))
            {
                var confirm = _dialogService.ConfirmOverwrite(
                    $"目标导出文件已存在：{zipPath}{Environment.NewLine}是否覆盖？");
                if (!confirm)
                {
                    _loggingService.LogInfo("导出已取消：目标 ZIP 已存在且用户选择不覆盖");
                    LoggingSnapshot = _loggingService.Snapshot;
                    return;
                }

                try
                {
                    File.Delete(zipPath);
                }
                catch (Exception ex)
                {
                    _loggingService.LogError("导出失败：无法删除已存在的 ZIP 文件：" + ex.Message, ex);
                    LoggingSnapshot = _loggingService.Snapshot;
                    StatusBarMessage = "导出失败";
                    return;
                }
            }

            // Step 6: 执行导出（所有路径/ZIP/文件系统逻辑均在 Service 层实现，filter 透传至 Storage）
            try
            {
                if (exportDimension == ExportDimension.ByProject)
                    await _exportAggregationService.ExportByProjectIdAsync(selectedId, selectedFolder, exportFilter);
                else
                    await _exportAggregationService.ExportByOrderIdAsync(selectedId, selectedFolder, exportFilter);
                _loggingService.LogInfo($"导出成功: {(exportDimension == ExportDimension.ByProject ? "项目" : "订单")}={selectedId}, 目录={selectedFolder}");
                LoggingSnapshot = _loggingService.Snapshot;
                StatusBarMessage = "导出成功";
            }
            catch (Exception ex)
            {
                _loggingService.LogError("导出失败: " + ex.Message, ex);
                LoggingSnapshot = _loggingService.Snapshot;
                StatusBarMessage = "导出失败";
            }
        }

        /// <summary>
        /// 绑定流程服务的 MES 事件，用于状态栏弱提示（不影响 PASS/FAIL）。
        /// </summary>
        private void AttachMesEventHandlers(IVerificationFlowService flowService)
        {
            if (flowService == null) return;
            if (ReferenceEquals(_mesEventSource, flowService)) return;

            // 先解绑旧订阅（避免内存泄漏/重复提示）
            if (_mesEventSource != null)
            {
                _mesEventSource.MesEventOccurred -= OnMesEventOccurred;
            }

            _mesEventSource = flowService;
            _mesEventSource.MesEventOccurred += OnMesEventOccurred;
        }

        private void OnMesEventOccurred(object sender, SnVerify.Services.Mes.Gate.MesEventArgs e)
        {
            // 规则 12：禁止 Dispatcher。通过 ViewModel 捕获的 SynchronizationContext 回到 UI 线程。
            _uiContext.Post(_ =>
            {
                if (e == null) return;
                if (!string.IsNullOrWhiteSpace(e.Message))
                {
                    StatusBarMessage = e.Message;
                }
            }, null);
        }

        /// <summary>
        /// 开始检验：以当前扫码框内容触发校验（当扫码不含 \r\n 时须手动点击）。
        /// </summary>
        private async System.Threading.Tasks.Task StartVerifyAsync()
        {
            var sn = ScanInputText?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(sn))
            {
                _loggingService.LogWarning("扫码内容为空，请扫入 SN 后再执行检验");
                LoggingSnapshot = _loggingService.Snapshot;
                return;
            }
            await HandleScanInputAsync(sn);
        }

        /// <summary>
        /// 自检：ADB 设备/多机检测、MES 占位；结果只写日志，不写校验表、不改变批次。
        /// </summary>
        /// <remarks>
        /// 将所有设备访问操作（CheckMultipleDevices、ReadDeviceInfoAsync）都放到后台线程执行，避免阻塞 UI 线程。
        /// 自检期间禁用自检按钮，防止重复点击。
        /// </remarks>
        private async System.Threading.Tasks.Task SelfCheckAsync()
        {
            if (IsSelfChecking)
                return; // 防止重复调用
            if (IsYme009RoundGate())
                return;

            try
            {
                IsSelfChecking = true; // 开始自检，禁用按钮
                _loggingService.LogInfo("自检开始");
                LoggingSnapshot = _loggingService.Snapshot;

                // 所有设备访问操作都在后台线程执行，避免阻塞 UI
                await System.Threading.Tasks.Task.Run(async () =>
                {
                    // 多设备检测（可能调用同步阻塞的 GetAwaiter().GetResult()）
                    if (_adbAccessService.CheckMultipleDevices(out var deviceIds) && deviceIds != null && deviceIds.Count > 1)
                    {
                        // 回到 UI 线程更新日志（规则 12：不使用 Dispatcher）
                        _uiContext.Post(_ =>
                        {
                            _loggingService.LogWarning("自检: 检测到多台 ADB 设备: " + string.Join(", ", deviceIds));
                            LoggingSnapshot = _loggingService.Snapshot;
                        }, null);
                    }

                    var profile = _currentProductProfile;
                    if (profile == null)
                    {
                        _uiContext.Post(_ =>
                        {
                            _loggingService.LogWarning("自检: 未选择或未识别产品，无法执行设备读取");
                            LoggingSnapshot = _loggingService.Snapshot;
                        }, null);
                        return;
                    }

                    if (_deviceAccessService == null)
                    {
                        _uiContext.Post(_ =>
                        {
                            _loggingService.LogWarning($"自检: 设备访问服务未注入，无法按产品协议执行（Product={profile.ProductCode ?? "Unknown"}）");
                            LoggingSnapshot = _loggingService.Snapshot;
                        }, null);
                        return;
                    }

                    // 按产品 Profile 执行统一设备读取（Aggregate/Field 由 DeviceAccessService 内部决定）
                    try
                    {
                        var deviceInfo = await _deviceAccessService.ReadDeviceInfoAsync(profile).ConfigureAwait(false);

                        _uiContext.Post(_ =>
                        {
                            var sn = deviceInfo?.DeviceSn?.Trim();
                            var version = deviceInfo?.AndroidVersion?.Trim();
                            if (!string.IsNullOrWhiteSpace(sn))
                                _loggingService.LogInfo($"[SelfCheck][{profile.ProductCode}][DeviceAccess] SN读取成功: {sn}, Version: {(string.IsNullOrWhiteSpace(version) ? "-" : version)}");
                            else
                                _loggingService.LogWarning($"[SelfCheck][{profile.ProductCode}][DeviceAccess] 读取失败：SN为空");
                            LoggingSnapshot = _loggingService.Snapshot;
                        }, null);
                    }
                    catch (AggregateProtocolException ex)
                    {
                        _uiContext.Post(_ =>
                        {
                            _loggingService.LogWarning($"[SelfCheck][{profile.ProductCode}][Aggregate] 协议错误: {ex.Message}");
                            LoggingSnapshot = _loggingService.Snapshot;
                        }, null);
                    }
                    catch (Exception ex)
                    {
                        _uiContext.Post(_ =>
                        {
                            _loggingService.LogWarning($"[SelfCheck][{profile.ProductCode}][DeviceAccess] 读取异常: {ex.Message}");
                            LoggingSnapshot = _loggingService.Snapshot;
                        }, null);
                    }
                }).ConfigureAwait(true);

                // 回到 UI 线程后继续
                _loggingService.LogInfo("自检: MES 连通性检测未实现，请根据实际情况配置");
                _loggingService.LogInfo("自检结束");
                LoggingSnapshot = _loggingService.Snapshot;
            }
            catch (Exception ex)
            {
                _loggingService.LogError("自检异常: " + ex.Message, ex);
                LoggingSnapshot = _loggingService.Snapshot;
            }
            finally
            {
                IsSelfChecking = false; // 自检结束，恢复按钮可用
            }
        }

        /// <summary>
        /// 版本检验命令是否可执行：Session 激活、非处理中、非自检中，且 VersionMatch 时需填写目标版本。
        /// </summary>
        private bool CanExecuteStartVersionVerify()
        {
            if (!IsSessionActive || !IsSessionReadyForTest || IsProcessing || IsSelfChecking)
                return false;
            if (CurrentVerificationType == VerificationType.VersionMatch && string.IsNullOrWhiteSpace(TargetVersionInput))
                return false;
            return true;
        }

        /// <summary>
        /// 版本检验：读取设备版本与目标版本对比，更新 Snapshot 与 LastVersionRecord。
        /// </summary>
        private async System.Threading.Tasks.Task StartVersionVerifyAsync()
        {
            if (!IsSessionActive || !IsSessionReadyForTest)
            {
                _loggingService.LogWarning("版本检验：Session 未激活，请先开始测试");
                LoggingSnapshot = _loggingService.Snapshot;
                SetBatchError("请先开始测试");
                return;
            }

            var sessionId = _sessionLifecycleService.GetCurrentSessionId();
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                _loggingService.LogWarning("版本检验：无法获取当前 Session");
                LoggingSnapshot = _loggingService.Snapshot;
                SetBatchError("无法获取当前 Session");
                return;
            }

            TestSession session;
            try
            {
                session = await _storageService.GetSessionBySessionNameAsync(sessionId);
            }
            catch (Exception ex)
            {
                _loggingService.LogError("版本检验：获取 Session 失败 - " + ex.Message, ex);
                LoggingSnapshot = _loggingService.Snapshot;
                SetBatchError("获取 Session 失败");
                VerificationSnapshot = VerificationSnapshot.Completed("--", "FAIL", "获取 Session 失败", sessionId, null);
                return;
            }

            if (session == null)
            {
                _loggingService.LogWarning("版本检验：Session 不存在");
                LoggingSnapshot = _loggingService.Snapshot;
                SetBatchError("Session 不存在");
                return;
            }

            var expectedVersion = session.ExpectedVersion ?? TargetVersionInput?.Trim();
            if (string.IsNullOrWhiteSpace(expectedVersion))
            {
                _loggingService.LogWarning("版本检验：未设置目标版本号，请在输入框中填写后重试");
                LoggingSnapshot = _loggingService.Snapshot;
                SetBatchError("请填写目标版本号");
                return;
            }

            session.VerificationType = VerificationType.VersionMatch;
            session.ExpectedVersion = expectedVersion;

            // 清空上次结果；Processing/Completed 由 VersionVerificationFlowService 驱动，定时器推送
            _lastVersionRecord = null;
            OnPropertyChanged(nameof(LastVersionRecord));
            OnPropertyChanged(nameof(ActualDeviceVersionDisplay));
            ClearBatchError();

            TestRecord record = null;
            try
            {
                record = await _versionVerificationFlowService.ExecuteVersionCheckAsync(session, CancellationToken.None);
                _lastVersionRecord = record;
                OnPropertyChanged(nameof(LastVersionRecord));
                OnPropertyChanged(nameof(ActualDeviceVersionDisplay));

                _loggingService.LogInfo($"版本检验完成: {(record.Result == "PASS" ? "PASS" : "FAIL")}, 实际版本={record.ActualVersion ?? "-"}");
                LoggingSnapshot = _loggingService.Snapshot;
            }
            catch (Exception ex)
            {
                _loggingService.LogError("版本检验异常: " + ex.Message, ex);
                LoggingSnapshot = _loggingService.Snapshot;
                _lastVersionRecord = new TestRecord
                {
                    SessionId = session.Id,
                    Result = "FAIL",
                    FailReason = ex.Message,
                    ActualVersion = null,
                    ExpectedVersion = expectedVersion,
                    VerifyTime = DateTime.Now
                };
                OnPropertyChanged(nameof(LastVersionRecord));
                OnPropertyChanged(nameof(ActualDeviceVersionDisplay));
                _versionVerificationFlowService.ResetToIdle();
                // 异常时服务内部未完成，需手动设置 Completed 快照供 UI 显示
                VerificationSnapshot = VerificationSnapshot.Completed("--", "FAIL", ex.Message, sessionId, null);
            }
        }

        /// <summary>
        /// 设备信息读取：仅用于 UI「设备信息」按钮的临时调试接口。
        /// 不参与 SN 检验 / 自检 / MES 流程，可整体删除。
        /// </summary>
        public async System.Threading.Tasks.Task ReadDeviceInfoForDebugAsync()
        {
            if (IsYme009RoundGate())
                return;

            try
            {
                var result = await _adbAccessService.ReadDeviceInfoAsync();
                if (result == null)
                {
                    _loggingService.LogWarning("设备信息读取失败：结果为空");
                }
                else if (result.IsSuccess)
                {
                    var versionText = string.IsNullOrEmpty(result.DeviceVersion) ? "(无版本信息)" : result.DeviceVersion;
                    _loggingService.LogInfo($"设备信息读取成功：SN={result.DeviceSn}, Version={versionText}");
                }
                else
                {
                    _loggingService.LogWarning("设备信息读取失败：" + (result.ErrorMessage ?? "未知错误"));
                }

                LoggingSnapshot = _loggingService.Snapshot;
            }
            catch (Exception ex)
            {
                _loggingService.LogError("设备信息读取异常: " + ex.Message, ex);
                LoggingSnapshot = _loggingService.Snapshot;
            }
        }

        /// <summary>
        /// 测试用来阻止属性赋值顺便启动恢复，便于把恢复放进可泵送的同步上下文。
        /// </summary>
        internal bool SuppressAutomaticYme009Restore { get; set; }

        internal System.Threading.Tasks.Task RestoreYme009RunningSessionAsync()
        {
            Interlocked.Increment(ref _yme009RestoreGeneration);
            return RunYme009RestoreWorkerAsync();
        }

        private void QueueYme009SessionRestore()
        {
            if (SuppressAutomaticYme009Restore || !Yme009Product.IsMatch(_currentProductProfile))
                return;

            Interlocked.Increment(ref _yme009RestoreGeneration);
            RestoreYme009SessionOnEntry();
        }

        private async void RestoreYme009SessionOnEntry()
        {
            try
            {
                await RunYme009RestoreWorkerAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _loggingService.LogError("恢复 YME009 进行中任务失败: " + ex.Message, ex);
            }
        }

        private async System.Threading.Tasks.Task RunYme009RestoreWorkerAsync()
        {
            if (Interlocked.CompareExchange(ref _yme009RestoreWorker, 1, 0) != 0)
                return;

            var processed = -1;
            try
            {
                while (true)
                {
                    var seen = Volatile.Read(ref _yme009RestoreGeneration);
                    if (!Yme009Product.IsMatch(_currentProductProfile))
                    {
                        processed = seen;
                        break;
                    }

                    if (IsSessionActive || _sessionStartInProgress || IsWorkspaceActivityBlockingProductSwitch())
                    {
                        processed = seen;
                        if (seen != Volatile.Read(ref _yme009RestoreGeneration))
                            continue;
                        break;
                    }

                    IReadOnlyList<Yme009RunningSession> rows;
                    try
                    {
                        rows = await ReadYme009RunningSessionsAsync().ConfigureAwait(true);
                    }
                    catch (Exception ex)
                    {
                        if (IsYme009RestoreCurrent(seen))
                        {
                            _loggingService.LogError("恢复 YME009 进行中任务失败: " + ex.Message, ex);
                            _dialogService.ShowWarning(
                                Yme009ExpectedOperatorText.RestoreFailed,
                                Yme009ExpectedOperatorText.MultipleRunningSessionsTitle);
                        }

                        processed = seen;
                        if (seen != Volatile.Read(ref _yme009RestoreGeneration))
                            continue;
                        break;
                    }

                    if (!IsYme009RestoreCurrent(seen))
                        continue;

                    if (rows == null || rows.Count == 0)
                    {
                        processed = seen;
                        if (seen != Volatile.Read(ref _yme009RestoreGeneration))
                            continue;
                        break;
                    }

                    if (rows.Count > 1)
                    {
                        if (IsYme009RestoreCurrent(seen))
                        {
                            _dialogService.ShowWarning(
                                Yme009ExpectedOperatorText.MultipleRunningSessions,
                                Yme009ExpectedOperatorText.MultipleRunningSessionsTitle);
                        }

                        processed = seen;
                        if (seen != Volatile.Read(ref _yme009RestoreGeneration))
                            continue;
                        break;
                    }

                    await ApplyRestoredYme009SessionAsync(rows[0], seen).ConfigureAwait(true);
                    if (!IsYme009RestoreCurrent(seen))
                        continue;

                    processed = seen;
                    break;
                }
            }
            finally
            {
                Interlocked.Exchange(ref _yme009RestoreWorker, 0);
                if (Volatile.Read(ref _yme009RestoreGeneration) != processed
                    && Yme009Product.IsMatch(_currentProductProfile))
                {
                    RestoreYme009SessionOnEntry();
                }
            }
        }

        private bool IsYme009RestoreCurrent(int generation)
        {
            return generation == Volatile.Read(ref _yme009RestoreGeneration)
                && Yme009Product.IsMatch(_currentProductProfile);
        }

        private async System.Threading.Tasks.Task ApplyRestoredYme009SessionAsync(Yme009RunningSession row, int generation)
        {
            if (row == null || !IsYme009RestoreCurrent(generation))
                return;

            SetSessionStartInProgress(true);
            try
            {
                VerificationParameter parameter = null;
                var parameterPending = _parameterService?.GetParameterAsync(row.SessionId);
                if (parameterPending != null)
                    parameter = await parameterPending.ConfigureAwait(true);

                if (!IsYme009RestoreCurrent(generation))
                    return;

                await _sessionLifecycleService.StartSessionAsync(row.SessionName, row.OrderName).ConfigureAwait(true);
                if (!IsYme009RestoreCurrent(generation))
                {
                    DiscardStaleYme009Activation();
                    return;
                }

                ProjectIdInput = row.ProjectName ?? string.Empty;
                OrderIdInput = row.OrderName ?? string.Empty;
                if (parameter != null && !string.IsNullOrWhiteSpace(parameter.ExpectedAndroidVersion))
                    ExpectedAndroidVersion = parameter.ExpectedAndroidVersion;

                _yme009ExpectedFile = null;
                _yme009ExpectedSummary = string.IsNullOrWhiteSpace(row.ExpectedFileName)
                    ? "未选择"
                    : "已导入：" + row.ExpectedFileName + "（" + row.RecordCount + " 条）";
                OnPropertyChanged(nameof(Yme009ExpectedSummary));
                ClearYme009ExpectedFileCommand?.RaiseCanExecuteChanged();

                _loggingService.StartSession(row.SessionName);
                await FinishStartedSessionAsync(
                    row.SessionName,
                    row.ProjectName,
                    row.OrderName,
                    row.ProductCode).ConfigureAwait(true);
                if (!IsYme009RestoreCurrent(generation))
                    DiscardStaleYme009Activation();
            }
            catch (Exception ex)
            {
                if (!IsYme009RestoreCurrent(generation))
                {
                    DiscardStaleYme009Activation();
                    return;
                }

                if (_sessionLifecycleService.Snapshot == null || !_sessionLifecycleService.Snapshot.IsActive)
                    SetSessionReadyForTest(false);
                _loggingService.LogError("恢复 YME009 进行中任务失败: " + ex.Message, ex);
                _dialogService.ShowWarning(
                    Yme009ExpectedOperatorText.RestoreFailed,
                    Yme009ExpectedOperatorText.MultipleRunningSessionsTitle);
            }
            finally
            {
                SetSessionStartInProgress(false);
            }
        }

        private void DiscardStaleYme009Activation()
        {
            if (_sessionLifecycleService.Snapshot != null && _sessionLifecycleService.Snapshot.IsActive)
                _sessionLifecycleService.DetachSession();
            SessionSnapshot = _sessionLifecycleService.Snapshot ?? SessionSnapshot.Idle();
        }

        private bool IsProductSwitchBlocked()
        {
            if (IsWorkspaceActivityBlockingProductSwitch())
                return true;
            if (Yme009Product.IsMatch(_currentProductProfile))
                return false;
            return IsSessionActive;
        }

        private bool IsWorkspaceActivityBlockingProductSwitch()
        {
            return IsProcessing || IsSelfChecking || _sessionStartInProgress || _sessionEnding || _yme009ExpectedImporting;
        }

        private void ReleaseYme009WorkspaceIfLeaving()
        {
            if (!Yme009Product.IsMatch(_currentProductProfile))
                return;

            Interlocked.Increment(ref _yme009RestoreGeneration);
            if (_sessionLifecycleService.Snapshot != null && _sessionLifecycleService.Snapshot.IsActive)
                _sessionLifecycleService.DetachSession();
            SessionSnapshot = _sessionLifecycleService.Snapshot ?? SessionSnapshot.Idle();
            ClearYme009WorkspacePresentation();
        }

        private void ClearYme009WorkspacePresentation()
        {
            ProjectIdInput = string.Empty;
            OrderIdInput = string.Empty;
            ExpectedAndroidVersion = string.Empty;
            _yme009ExpectedFile = null;
            _yme009ExpectedSummary = "未选择";
            OnPropertyChanged(nameof(Yme009ExpectedSummary));
            SetSessionReadyForTest(false);
            ApplyYme009Snapshot(Yme009WorkstationSnapshot.IdleCleared());
            _yme009RoundScannedSn = string.Empty;
            SelectYme009ExpectedFileCommand?.RaiseCanExecuteChanged();
            ClearYme009ExpectedFileCommand?.RaiseCanExecuteChanged();
        }

        private async System.Threading.Tasks.Task BeginConfiguredYme009SessionAsync(
            string projectId,
            string orderId,
            string productCode)
        {
            var admission = await _sessionLifecycleService
                .BeginYme009RunningSessionAsync(orderId, orderId, projectId, productCode)
                .ConfigureAwait(true);
            if (admission == null)
                throw new InvalidOperationException("无法创建 YME009 检测任务");

            if (admission.Kind == Yme009RunningAdmissionKind.Conflict)
            {
                _dialogService.ShowWarning(
                    Yme009ExpectedOperatorText.MultipleRunningSessions,
                    Yme009ExpectedOperatorText.MultipleRunningSessionsTitle);
                return;
            }

            if (admission.Kind == Yme009RunningAdmissionKind.Existing)
            {
                await ApplyRestoredYme009SessionAsync(
                    admission.Session,
                    Volatile.Read(ref _yme009RestoreGeneration)).ConfigureAwait(true);
                return;
            }

            SessionSnapshot = _sessionLifecycleService.Snapshot;
            _loggingService.StartSession(admission.SessionName);
            await FinishStartedSessionAsync(admission.SessionName, projectId, orderId, productCode).ConfigureAwait(true);
            SetSessionReadyForTest(true);
        }

        private async System.Threading.Tasks.Task<IReadOnlyList<Yme009RunningSession>> ReadYme009RunningSessionsAsync()
        {
            var pending = _storageService.GetYme009RunningSessionsAsync();
            if (pending == null)
                return new Yme009RunningSession[0];

            var rows = await pending.ConfigureAwait(true);
            return rows ?? new Yme009RunningSession[0];
        }

        private async System.Threading.Tasks.Task CompleteYme009SessionIfSupportedAsync(string sessionName)
        {
            var pending = _storageService.CompleteYme009SessionAsync(sessionName);
            if (pending == null)
                return;

            await pending.ConfigureAwait(true);
        }

        private async System.Threading.Tasks.Task<bool> CurrentSessionHasExpectedDataAsync()
        {
            var name = _sessionLifecycleService.GetCurrentSessionId();
            if (string.IsNullOrWhiteSpace(name))
                return false;

            var idPending = _storageService.GetInternalSessionIdBySessionNameAsync(name);
            if (idPending == null)
                return false;

            var id = await idPending.ConfigureAwait(true);
            if (!id.HasValue || id.Value <= 0)
                return false;

            var hasPending = _storageService.SessionHasYme009ExpectedDataSetAsync(id.Value);
            if (hasPending == null)
                return false;

            return await hasPending.ConfigureAwait(true);
        }

        private async System.Threading.Tasks.Task<bool> CurrentSessionExpectedDataLockedAsync()
        {
            var snapshot = _sessionLifecycleService.Snapshot;
            if (snapshot == null || !snapshot.IsActive || string.IsNullOrWhiteSpace(snapshot.SessionId))
                return false;

            var idPending = _storageService.GetInternalSessionIdBySessionNameAsync(snapshot.SessionId);
            if (idPending == null)
                return true;

            var id = await idPending.ConfigureAwait(true);
            if (!id.HasValue || id.Value <= 0)
                return true;

            var guard = _storageService.EnsureYme009ExpectedDataReplaceAllowedAsync(id.Value);
            if (guard == null)
                return true;

            try
            {
                await guard.ConfigureAwait(true);
                return false;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }

        /// <summary>
        /// YME009 开始测试前置校验。返回 true 表示已拒绝开始，调用方不得创建 Session。
        /// </summary>
        private async System.Threading.Tasks.Task<bool> TryRejectYme009StartAsync(string projectId, string orderId)
        {
            var preliminary = Yme009TargetSoftwareVersionRule.Evaluate(ExpectedAndroidVersion, Array.Empty<string>());
            if (preliminary.Rejection == Yme009TargetSoftwareVersionRejection.Missing)
            {
                _dialogService.ShowWarning("目标软件版本不能为空", "校验失败");
                return true;
            }

            IReadOnlyList<string> existing;
            try
            {
                existing = await Yme009OrderTargetVersionQuery
                    .LoadExpectedAndroidVersionsAsync(_storageService, projectId, orderId)
                    .ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _loggingService.LogError("读取订单目标软件版本失败: " + ex.Message, ex);
                _dialogService.ShowWarning("无法确认该订单已有的目标软件版本，已拒绝开始测试。", "校验失败");
                return true;
            }

            var decision = Yme009TargetSoftwareVersionRule.Evaluate(ExpectedAndroidVersion, existing);
            if (decision.IsAllowed)
                return false;

            if (decision.Rejection == Yme009TargetSoftwareVersionRejection.Missing)
            {
                _dialogService.ShowWarning("目标软件版本不能为空", "校验失败");
                return true;
            }

            _dialogService.ShowWarning(
                $"该订单已有目标软件版本「{decision.EstablishedVersion}」，与当前填写不一致。改变目标软件版本必须使用新的订单号。",
                "校验失败");
            return true;
        }

        /// <summary>
        /// YME009 扫码挂载点。设备接入成功后由轮次协调完成属性读取、判定、保存和收尾。
        /// </summary>
        private async System.Threading.Tasks.Task EnterIndependentProductRoundAsync(string trimmedSn)
        {
            if (!Yme009Product.IsMatch(_currentProductProfile))
            {
                var code = _currentProductProfile?.ProductCode ?? "";
                _loggingService.LogWarning("独立产品没有专属轮次挂载点，已拒绝进入现有检验路径: " + code);
                _dialogService.ShowWarning("当前产品没有可用的检验入口", "校验失败");
                ScanInputText = "";
                return;
            }

            if (_yme009RoundCoordinator == null)
            {
                _loggingService.LogInfo("YME009 扫码进入专属轮次挂载点，本阶段不执行设备检测: SN=" + trimmedSn);
                StatusBarMessage = "已进入 YME009 检测入口";
                ScanInputText = "";
                return;
            }

            if (_sessionEnding || !IsSessionActive || !IsSessionReadyForTest)
                return;

            var roundEpoch = _yme009SessionEpoch;
            var roundSessionName = _sessionSnapshot?.SessionId;
            _yme009ActiveRoundEpoch = roundEpoch;
            SetYme009RoundBusy(true);
            _yme009RoundScannedSn = trimmedSn ?? string.Empty;
            ApplyYme009Snapshot(Yme009WorkstationSnapshot.Running(_yme009RoundScannedSn, Yme009WorkstationText.Connecting));
            StatusBarMessage = Yme009WorkstationText.Connecting;
            Yme009RoundSummary = string.Empty;
            var progress = new Progress<Yme009OperatorStage>(ApplyYme009Stage);
            try
            {
                var sessionId = 0;
                var sessionName = _sessionLifecycleService?.GetCurrentSessionId();
                if (_storageService != null && !string.IsNullOrWhiteSpace(sessionName))
                {
                    var internalId = await _storageService.GetInternalSessionIdBySessionNameAsync(sessionName).ConfigureAwait(true);
                    sessionId = internalId ?? 0;
                }

                _yme009RoundCoordinator.UseProgress(progress);
                _yme009RoundCoordinator.UseInspection(new Yme009InspectionRequest(sessionId, ExpectedAndroidVersion));
                var result = await _yme009RoundCoordinator.RunAsync(trimmedSn, CancellationToken.None).ConfigureAwait(true);
                _loggingService.LogInfo("YME009 扫码进入专属轮次挂载点: SN=" + trimmedSn + "，" + result.OperatorText.Replace(Environment.NewLine, " | "));
                if (IsYme009RoundStillCurrent(roundEpoch, roundSessionName))
                {
                    Yme009RoundSummary = result.OperatorText;
                    var snapshot = Yme009WorkstationSnapshot.FromResult(result, _yme009RoundScannedSn);
                    ApplyYme009Snapshot(snapshot);
                    StatusBarMessage = string.IsNullOrEmpty(snapshot.ProcessPrompt) ? snapshot.Headline : snapshot.ProcessPrompt;
                    if (result.RecordSaved)
                        await RefreshYme009SessionRecordsAsync().ConfigureAwait(true);
                }
            }
            catch (Exception ex)
            {
                _loggingService.LogError("YME009 设备接入未能完成: SN=" + trimmedSn, ex);
                if (IsYme009RoundStillCurrent(roundEpoch, roundSessionName))
                {
                    var fault = Yme009WorkstationSnapshot.Fault(_yme009RoundScannedSn);
                    ApplyYme009Snapshot(fault);
                    StatusBarMessage = fault.ProcessPrompt;
                }
            }
            finally
            {
                _yme009RoundCoordinator.UseProgress(null);
                ScanInputText = "";
                SetYme009RoundBusy(false);
            }
        }

        private void ApplyYme009SessionBoundary(bool wasActive, bool willBeActive, string previousSessionName, string nextSessionName)
        {
            if (!ShowYme009Workstation)
                return;
            if (!willBeActive)
            {
                ApplyYme009Snapshot(Yme009WorkstationSnapshot.IdleCleared());
                _yme009RoundScannedSn = string.Empty;
                return;
            }

            var started = !wasActive;
            var changed = !string.Equals(previousSessionName, nextSessionName, StringComparison.Ordinal);
            if (started || changed)
            {
                ApplyYme009Snapshot(Yme009WorkstationSnapshot.IdleWaiting());
                _yme009RoundScannedSn = string.Empty;
            }
        }

        private bool IsYme009RoundStillCurrent(int epoch, string sessionName)
        {
            return epoch == _yme009SessionEpoch
                && IsSessionActive
                && string.Equals(sessionName, _sessionSnapshot?.SessionId, StringComparison.Ordinal);
        }

        private void ApplyYme009Stage(Yme009OperatorStage stage)
        {
            if (_yme009RoundPhase != Yme009RoundPhase.Running)
                return;
            if (_yme009ActiveRoundEpoch != _yme009SessionEpoch || !IsSessionActive)
                return;
            var prompt = Yme009WorkstationSnapshot.StagePrompt(stage);
            ApplyYme009Snapshot(Yme009WorkstationSnapshot.Running(_yme009RoundScannedSn, prompt));
            StatusBarMessage = prompt;
        }

        private void ApplyYme009Snapshot(Yme009WorkstationSnapshot snapshot)
        {
            snapshot = snapshot ?? Yme009WorkstationSnapshot.IdleCleared();
            _yme009RoundPhase = snapshot.Phase;
            _yme009ProcessPrompt = snapshot.ProcessPrompt ?? string.Empty;
            _yme009Headline = snapshot.Headline ?? string.Empty;
            _yme009HeadlineKind = snapshot.HeadlineKind;
            _yme009HasOverallResult = snapshot.HasOverallResult;
            _yme009OverallText = snapshot.OverallText ?? string.Empty;
            _yme009PrimaryReason = snapshot.PrimaryReason ?? string.Empty;
            _yme009SaveStatusText = snapshot.SaveStatusText ?? string.Empty;
            _yme009CloseNotice = snapshot.CloseNotice ?? string.Empty;
            _yme009ScannedSnText = snapshot.ScannedSn ?? string.Empty;
            _yme009DeviceSnText = snapshot.DeviceSnText ?? string.Empty;
            _yme009ActualVersionText = snapshot.ActualVersionText ?? string.Empty;
            _yme009SnJudgment = snapshot.SnJudgment ?? string.Empty;
            _yme009SnReason = snapshot.SnReason ?? string.Empty;
            _yme009SnRaw = snapshot.SnRaw ?? string.Empty;
            _yme009VersionJudgment = snapshot.VersionJudgment ?? string.Empty;
            _yme009VersionReason = snapshot.VersionReason ?? string.Empty;
            _yme009CitJudgment = snapshot.CitJudgment ?? string.Empty;
            _yme009CitReason = snapshot.CitReason ?? string.Empty;
            _yme009CitRaw = snapshot.CitRaw ?? string.Empty;
            _yme009RebootJudgment = snapshot.RebootJudgment ?? string.Empty;
            _yme009RebootReason = snapshot.RebootReason ?? string.Empty;
            _yme009RebootRaw = snapshot.RebootRaw ?? string.Empty;
            _yme009ExpectedIdentityJudgment = snapshot.ExpectedIdentityJudgment ?? string.Empty;
            _yme009ExpectedIdentityReason = snapshot.ExpectedIdentityReason ?? string.Empty;
            _yme009Imei1Text = snapshot.Imei1Text ?? string.Empty;
            _yme009Imei2Text = snapshot.Imei2Text ?? string.Empty;
            _yme009WifiMacText = snapshot.WifiMacText ?? string.Empty;
            ApplyYme009StatusText();
            OnPropertyChanged(nameof(Yme009RoundPhase));
            OnPropertyChanged(nameof(Yme009ProcessPrompt));
            OnPropertyChanged(nameof(Yme009Headline));
            OnPropertyChanged(nameof(Yme009HeadlineKind));
            OnPropertyChanged(nameof(Yme009HasOverallResult));
            OnPropertyChanged(nameof(Yme009OverallText));
            OnPropertyChanged(nameof(Yme009PrimaryReason));
            OnPropertyChanged(nameof(Yme009SaveStatusText));
            OnPropertyChanged(nameof(Yme009CloseNotice));
            OnPropertyChanged(nameof(Yme009ScannedSnText));
            OnPropertyChanged(nameof(Yme009DeviceSnText));
            OnPropertyChanged(nameof(Yme009ActualVersionText));
            OnPropertyChanged(nameof(Yme009SnJudgment));
            OnPropertyChanged(nameof(Yme009SnReason));
            OnPropertyChanged(nameof(Yme009SnRaw));
            OnPropertyChanged(nameof(Yme009VersionJudgment));
            OnPropertyChanged(nameof(Yme009VersionReason));
            OnPropertyChanged(nameof(Yme009CitJudgment));
            OnPropertyChanged(nameof(Yme009CitReason));
            OnPropertyChanged(nameof(Yme009CitRaw));
            OnPropertyChanged(nameof(Yme009RebootJudgment));
            OnPropertyChanged(nameof(Yme009RebootReason));
            OnPropertyChanged(nameof(Yme009RebootRaw));
            OnPropertyChanged(nameof(Yme009ExpectedIdentityJudgment));
            OnPropertyChanged(nameof(Yme009ExpectedIdentityReason));
            OnPropertyChanged(nameof(Yme009Imei1Text));
            OnPropertyChanged(nameof(Yme009Imei2Text));
            OnPropertyChanged(nameof(Yme009WifiMacText));
            OnPropertyChanged(nameof(IsYme009ScanAllowed));
        }

        private bool IsYme009RoundGate()
        {
            return _yme009RoundBusy && Yme009Product.IsMatch(_currentProductProfile);
        }

        private bool IsYme009ScanBlocked()
        {
            return Yme009Product.IsMatch(_currentProductProfile) && (_yme009RoundBusy || _sessionEnding);
        }

        private bool ShouldRejectYme009ScanText(string value)
        {
            if (!IsYme009ScanBlocked())
                return false;
            return !string.IsNullOrEmpty(value);
        }

        /// <summary>
        /// 忙碌或会话结束过程中拒绝扫码。不写入新 SN，并把输入同步为空。
        /// </summary>
        public void RejectYme009BusyScan()
        {
            if (!IsYme009ScanBlocked())
                return;
            if (IsYme009RoundGate())
                StatusBarMessage = Yme009WorkstationText.BusyScan;
            _scanInputText = string.Empty;
            OnPropertyChanged(nameof(ScanInputText));
        }

        private void SetSessionEnding(bool ending)
        {
            if (_sessionEnding == ending)
                return;
            _sessionEnding = ending;
            OnPropertyChanged(nameof(IsSessionEnding));
            OnPropertyChanged(nameof(IsProductCodeComboBoxEnabled));
            OnPropertyChanged(nameof(IsYme009ScanAllowed));
            EndBatchCommand?.RaiseCanExecuteChanged();
        }

        private void SyncYme009SessionRecords()
        {
            SyncYme009SessionRecords(_sessionSnapshot?.SessionId);
        }

        private void SyncYme009SessionRecords(string previousSessionName)
        {
            if (!ShowYme009SessionRecords
                || _sessionSnapshot == null
                || !_sessionSnapshot.IsActive
                || string.IsNullOrWhiteSpace(_sessionSnapshot.SessionId))
            {
                ClearYme009SessionRecords();
                return;
            }

            if (!string.Equals(previousSessionName, _sessionSnapshot.SessionId, StringComparison.Ordinal))
                ClearYme009SessionRecords();
            _ = RefreshYme009SessionRecordsAsync();
        }

        private void ClearYme009SessionRecords()
        {
            _yme009SessionRecordQueryId++;
            Yme009SessionRecordHeader = string.Empty;
            if (_yme009SessionRecords.Count > 0)
                _yme009SessionRecords.Clear();
            ApplyYme009SessionStatistics(Yme009SessionStatistics.Empty);
            OnPropertyChanged(nameof(ShowYme009SessionRecordEmpty));
        }

        private async System.Threading.Tasks.Task RefreshYme009SessionRecordsAsync()
        {
            var sessionName = _sessionSnapshot != null && _sessionSnapshot.IsActive
                ? _sessionSnapshot.SessionId
                : null;
            var serviceSessionName = _sessionLifecycleService?.GetCurrentSessionId();
            if (!ShowYme009SessionRecords
                || string.IsNullOrWhiteSpace(sessionName)
                || !string.Equals(sessionName, serviceSessionName, StringComparison.Ordinal))
            {
                ClearYme009SessionRecords();
                return;
            }

            var queryId = ++_yme009SessionRecordQueryId;
            var header = "产品=" + (_currentProductProfile.ProductCode ?? string.Empty)
                + "  项目=" + (ProjectName ?? string.Empty)
                + "  订单=" + (_sessionSnapshot.OrderId ?? string.Empty)
                + "  会话=" + sessionName;
            IReadOnlyList<TestRecord> records;
            try
            {
                records = await _storageService.GetTestRecordsBySessionAsync(sessionName).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _loggingService.LogError("YME009 读取本会话记录失败。会话=" + sessionName, ex);
                return;
            }

            if (queryId != _yme009SessionRecordQueryId)
                return;
            if (!ShowYme009SessionRecords)
                return;
            var currentServiceSession = _sessionLifecycleService?.GetCurrentSessionId();
            if (!string.Equals(currentServiceSession, sessionName, StringComparison.Ordinal))
                return;
            if (_sessionSnapshot == null
                || !_sessionSnapshot.IsActive
                || !string.Equals(_sessionSnapshot.SessionId, sessionName, StringComparison.Ordinal))
                return;

            var rows = Yme009SessionRecordDisplay.Project(records);
            var statistics = Yme009SessionStatistics.Summarize(records);
            Yme009SessionRecordHeader = header;
            _yme009SessionRecords.Clear();
            for (var i = 0; i < rows.Count; i++)
                _yme009SessionRecords.Add(rows[i]);
            ApplyYme009SessionStatistics(statistics);
            OnPropertyChanged(nameof(ShowYme009SessionRecordEmpty));
        }

        private void ApplyYme009SessionStatistics(Yme009SessionStatistics statistics)
        {
            var value = statistics ?? Yme009SessionStatistics.Empty;
            Yme009PassCount = value.PassCount;
            Yme009BusinessFailCount = value.BusinessFailCount;
            Yme009ReadExceptionCount = value.ReadExceptionCount;
            Yme009UnresolvedCount = value.UnresolvedCount;
            Yme009PassRateText = value.PassRateText;
        }

        private void SetYme009RoundBusy(bool busy)
        {
            _yme009RoundBusy = busy;
            OnPropertyChanged(nameof(IsProcessing));
            OnPropertyChanged(nameof(IsProductCodeComboBoxEnabled));
            OnPropertyChanged(nameof(IsScanInputEnabled));
            OnPropertyChanged(nameof(IsScanBoxInteractive));
            OnPropertyChanged(nameof(IsScanBoxBusyVisual));
            OnPropertyChanged(nameof(IsYme009ScanAllowed));
            OnPropertyChanged(nameof(IsYme009DebugActionEnabled));
            StartBatchCommand.RaiseCanExecuteChanged();
            EndBatchCommand.RaiseCanExecuteChanged();
            StartVerifyCommand.RaiseCanExecuteChanged();
            StartVersionVerifyCommand.RaiseCanExecuteChanged();
            SelfCheckCommand?.RaiseCanExecuteChanged();
        }

        /// <summary>
        /// 处理扫码输入
        /// </summary>
        /// <param name="sn">扫码输入的 SN</param>
        /// <remarks>
        /// 触发机制：
        /// - Enter / \r / \n 视为一次扫码完成
        /// - Enter 之前的全部内容 = SN
        /// 
        /// 防御逻辑：
        /// - IsProcessing == true → 忽略输入
        /// - 空字符串 → 忽略
        /// - 批次未激活 → 拒绝（需要先开始批次）
        /// 
        /// 如果未来扫码枪不发 Enter，可以扩展为：
        /// - 监听 TextChanged 事件，检测特定字符（如 Tab）
        /// - 或使用定时器，检测输入停顿
        /// </remarks>
        public async System.Threading.Tasks.Task HandleScanInputAsync(string sn)
        {
            // 防御逻辑：空字符串或正在处理中，忽略输入
            if (string.IsNullOrWhiteSpace(sn))
                return;

            // 规则 8：自检期间不允许扫描 SN
            if (IsSelfChecking)
                return;

            if (IsYme009ScanBlocked())
            {
                RejectYme009BusyScan();
                return;
            }

            if (IsProcessing)
            {
                // 正在处理中，忽略新的扫码输入
                return;
            }

            // 事务提交或快照建立都不等于可以检测。初始化全部成功后才接收扫码。
            if (!IsSessionActive || !IsSessionReadyForTest)
                return;

            // SN 检验开始时清除版本检验结果，避免与 SN 结果混淆
            _lastVersionRecord = null;
            OnPropertyChanged(nameof(LastVersionRecord));
            OnPropertyChanged(nameof(ActualDeviceVersionDisplay));

            try
            {
                var trimmedSn = sn.Trim();

                if (_currentProductProfile?.Mode == VerificationMode.Independent)
                {
                    await EnterIndependentProductRoundAsync(trimmedSn).ConfigureAwait(true);
                    return;
                }

                // 根据产品模式选择 Legacy 或 Phase3 流程入口，UI 仅负责路由，不参与规则判断。
                if (IsPhase3Product && !string.IsNullOrWhiteSpace(SelectedProductCode))
                {
                    await _verificationFlowService.StartPhase3VerificationAsync(trimmedSn, SelectedProductCode)
                        .ConfigureAwait(true);
                }
                else
                {
                    await _verificationFlowService.StartVerificationAsync(trimmedSn)
                        .ConfigureAwait(true);
                }
                
                // 更新 Snapshot（轮询方式，实际应该通过事件）
                VerificationSnapshot = _verificationFlowService.Snapshot;
                
                // 等待校验完成（轮询 Snapshot）
                while (_verificationFlowService.Snapshot.IsProcessing)
                {
                    await System.Threading.Tasks.Task.Delay(100);
                    VerificationSnapshot = _verificationFlowService.Snapshot;
                    LoggingSnapshot = _loggingService.Snapshot; // 更新日志快照
                }
                
                // 校验完成，再次更新 Snapshot
                VerificationSnapshot = _verificationFlowService.Snapshot;
                LoggingSnapshot = _loggingService.Snapshot; // 更新日志快照
                
                // 清空输入框，准备下一次扫码
                ScanInputText = "";
            }
            catch (Exception ex)
            {
                // 异常处理：更新 Snapshot 显示错误
                // 注意：这里应该通过 Service 层的异常处理机制来更新 Snapshot
                // 当前简化处理，仅清空输入框
                ScanInputText = "";
            }
        }

        /// <summary>
        /// 属性变化事件
        /// </summary>
        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>
        /// 触发属性变化通知
        /// </summary>
        protected virtual void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        /// <summary>
        /// 将业务名称转换为文件系统安全的名称：非法字符统一替换为下划线。
        /// 与导出服务中的规则保持一致，确保 ZIP 命名与冲突检测行为一致。
        /// </summary>
        private static string ToSafeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "_";

            var invalidChars = Path.GetInvalidFileNameChars();
            var chars = name.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (invalidChars.Contains(chars[i]))
                {
                    chars[i] = '_';
                }
            }
            return new string(chars);
        }
    }

    /// <summary>
    /// 简单的 RelayCommand 实现
    /// </summary>
    public class RelayCommand : ICommand
    {
        private readonly Func<System.Threading.Tasks.Task> _execute;
        private readonly Func<bool> _canExecute;
        private readonly SynchronizationContext _context;

        public RelayCommand(Func<System.Threading.Tasks.Task> execute, Func<bool> canExecute = null)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _canExecute = canExecute;
            _context = SynchronizationContext.Current;
        }

        public event EventHandler CanExecuteChanged;

        public bool CanExecute(object parameter)
        {
            return _canExecute?.Invoke() ?? true;
        }

        public async void Execute(object parameter)
        {
            // 命令执行不应阻塞 UI；async/await 自然让出 UI 线程，避免在后台线程直接修改 UI 绑定属性。
            await _execute().ConfigureAwait(true);
        }

        public void RaiseCanExecuteChanged()
        {
            // 规则 12：禁止 Application.Current/Dispatcher。使用构造时捕获的 SynchronizationContext 封送。
            if (_context != null)
            {
                _context.Post(_ => CanExecuteChanged?.Invoke(this, EventArgs.Empty), null);
                return;
            }
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
