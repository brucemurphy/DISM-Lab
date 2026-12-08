Imports System.IO
Imports System.Management
Imports System.Net.Http
Imports System.Runtime.InteropServices
Imports System.Security.Principal
Imports System.Text
Imports System.Text.Json
Imports System.Text.RegularExpressions
Imports System.Threading
Imports System.Diagnostics
Imports System.Linq
Imports System.Windows.Interop
Imports System.Windows.Media.Effects
Imports System.Windows.Threading
Imports Microsoft.Win32
Imports Microsoft.Win32.SafeHandles
Imports WinForms = System.Windows.Forms
'start
Class MainWindow
    Private Shared ReadOnly httpClient As New HttpClient()
    Private ReadOnly _updateService As New GitHubUpdateService()
    Private ReadOnly _userSettings As UserSettings = UserSettingsStore.Load()
    Private _updateCheckInProgress As Boolean
    Private _isMounted As Boolean = False
    Private _wimPath As String = Nothing
    Private ReadOnly Property IsSelectedFfu As Boolean
        Get
            Return String.Equals(Path.GetExtension(_wimPath), ".ffu", StringComparison.OrdinalIgnoreCase)
        End Get
    End Property
    Private Const BaseTitle As String = "DISM Lab"

    ' HDD indicator
    Private _dismBlinkTimer As DispatcherTimer
    Private _dismActive As Boolean = False
    Private ReadOnly _rand As New Random()

    ' Size-based progress fields
    Private _imageSizes As New Dictionary(Of Integer, Long)()
    Private ReadOnly _wimImageMetadata As New Dictionary(Of Integer, WimImageInfo)()
    Private _selectedWimDetailGeneration As Integer
    Private _expectedMountSizeBytes As Long = 0
    Private _mountMonitorCts As CancellationTokenSource

    ' Serialize DISM operations to avoid overlapping process executions
    Private ReadOnly _dismOpLock As New SemaphoreSlim(1, 1)

    ' Debouncing fields for progress updates
    Private _lastReportedBytes As Long = -1
    Private _lastReportedPercentage As Integer = -1

    ' Track if an operation is in progress
    Private _operationInProgress As Boolean = False

    ' Track background DISM/process activity to gate UI controls
    Private _activeProcessCount As Integer = 0

    ' Cached WinPE manifest details (labpe.log)
    Private _labPeManifest As LabPeManifestInfo = Nothing

    ' App data paths
    Private Shared ReadOnly AppStorageRoot As String = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DISM_Lab")
    Private Shared ReadOnly LogsDirectory As String = Path.Combine(AppStorageRoot, "Logs")
    Private Shared ReadOnly ImageLogRelativeFolder As String = Path.Combine("DISM_Lab", "Logs")
    Private Const ImageLogFileName As String = "labpe.log"
    Private ReadOnly _logSyncRoot As New Object()

    Private ReadOnly Property WinPeRootDirectory As String
        Get
            Return _userSettings.WinPeRootPath
        End Get
    End Property

    Private ReadOnly Property ManifestFilePath As String
        Get
            Return Path.Combine(WinPeRootDirectory, "labpe-manifest.json")
        End Get
    End Property

    Private ReadOnly Property WinPeMountDirectory As String
        Get
            Return Path.Combine(WinPeRootDirectory, "Mount")
        End Get
    End Property

    Private ReadOnly Property WinPeMediaDirectory As String
        Get
            Return Path.Combine(WinPeRootDirectory, "media")
        End Get
    End Property

    Private ReadOnly Property MountFolderInput As TextBox
        Get
            Return TryCast(FindName("MountFolderTextBox"), TextBox)
        End Get
    End Property

    Private ReadOnly Property WinPeFolderInput As TextBox
        Get
            Return TryCast(FindName("WinPeFolderTextBox"), TextBox)
        End Get
    End Property

    Private ReadOnly Property MountFolderBrowseButton As Button
        Get
            Return TryCast(FindName("BrowseMountFolderButton"), Button)
        End Get
    End Property

    Private ReadOnly Property WinPeFolderBrowseButton As Button
        Get
            Return TryCast(FindName("BrowseWinPeFolderButton"), Button)
        End Get
    End Property

    Private ReadOnly Property WorkspaceFolderStatus As TextBlock
        Get
            Return TryCast(FindName("WorkspaceFolderStatusText"), TextBlock)
        End Get
    End Property

    ' Fields for driver/update selection UI
    Private _selectedDriverFiles As New List(Of String)()
    Private _selectedUpdateFiles As New List(Of String)()
    Private _driverSelectionMode As Boolean = False
    Private _updateSelectionMode As Boolean = False

    ' Compiled regex instances (allocation reduction)
    Private Shared ReadOnly IndexLineRegex As New Regex("^Index\s*:\s*(\d+)$", RegexOptions.IgnoreCase Or RegexOptions.Compiled)
    Private Shared ReadOnly NameLineRegex As New Regex("^Name\s*:\s*(.+)$", RegexOptions.IgnoreCase Or RegexOptions.Compiled)
    Private Shared ReadOnly DescLineRegex As New Regex("^Description\s*:\s*(.+)$", RegexOptions.IgnoreCase Or RegexOptions.Compiled)
    Private Shared ReadOnly SizeLineRegex As New Regex("^Size\s*:\s*([\d,]+)\s*bytes$", RegexOptions.IgnoreCase Or RegexOptions.Compiled)
    Private Shared ReadOnly SelectedIndexRegex As New Regex("^Index\s+(\d+):", RegexOptions.IgnoreCase Or RegexOptions.Compiled)

    Private Enum WinPeWizardState
        Idle
        SelectingArchitecture
        SelectingOptionalComponents
    End Enum

    Private Enum RestartManagerApplicationType As Integer
        Unknown = 0
        MainWindow = 1
        OtherWindow = 2
        Service = 3
        Explorer = 4
        Console = 5
        Critical = 1000
    End Enum

    <StructLayout(LayoutKind.Sequential)>
    Private Structure NativeFileTime
        Public LowDateTime As UInteger
        Public HighDateTime As UInteger
    End Structure

    <StructLayout(LayoutKind.Sequential)>
    Private Structure RestartManagerUniqueProcess
        Public ProcessId As UInteger
        Public StartTime As NativeFileTime
    End Structure

    <StructLayout(LayoutKind.Sequential, CharSet:=CharSet.Unicode)>
    Private Structure RestartManagerProcessInfo
        Public Process As RestartManagerUniqueProcess
        <MarshalAs(UnmanagedType.ByValTStr, SizeConst:=256)>
        Public ApplicationName As String
        <MarshalAs(UnmanagedType.ByValTStr, SizeConst:=64)>
        Public ServiceShortName As String
        Public ApplicationType As RestartManagerApplicationType
        Public ApplicationStatus As UInteger
        Public TerminalServicesSessionId As UInteger
        <MarshalAs(UnmanagedType.Bool)>
        Public Restartable As Boolean
    End Structure

    Private Class MountLockingProcess
        Public Property ProcessId As Integer
        Public Property ProcessName As String
        Public Property ApplicationName As String
        Public Property StartTimeFileTime As Long
        Public Property IsServiceOrCritical As Boolean
    End Class

    ' Timing constants for UI operations
    Private Const ProgressResetDelayMs As Integer = 1000
    Private Const MonitoringPollIntervalMs As Integer = 500
    Private Const SelectionModeSpinDelayMs As Integer = 100
    Private Const MonitorCancellationTimeoutMs As Integer = 2000
    Private Const SuccessDisplayDelayMs As Integer = 3000
    Private Const ProgressUpdateThresholdBytes As Long = 1048576
    Private Const MinWinPeWorkspaceFreeBytes As Long = 4L * 1024 * 1024 * 1024
    Private Const ErrorMoreData As Integer = 234
    Private Const ErrorSharingViolation As Integer = 32
    Private Const ErrorLockViolation As Integer = 33
    Private Const DeleteAccess As UInteger = &H10000UI
    Private Const FileShareRead As UInteger = &H1UI
    Private Const FileShareWrite As UInteger = &H2UI
    Private Const FileShareDelete As UInteger = &H4UI
    Private Const OpenExisting As UInteger = 3UI
    Private Const FileFlagBackupSemantics As UInteger = &H2000000UI
    Private Shared ReadOnly ProtectedMountLockProcessNames As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {
        "System", "Registry", "smss", "csrss", "wininit", "services", "lsass", "winlogon", "dwm", "fontdrvhost"
    }

    Private Const DwmwaUseImmersiveDarkMode As Integer = 20
    Private Const MaxFat32PartitionBytes As Long = CLng(32) * 1024 * 1024 * 1024
    Private Const DefaultBootPartitionBytes As Long = 4L * 1024 * 1024 * 1024
    Private Const MinBootPartitionBytes As Long = 2L * 1024 * 1024 * 1024
    Private Const MinDataPartitionBytes As Long = 2L * 1024 * 1024 * 1024
    Private Const WinPeBootDriveLetter As Char = "P"c
    Private Const WinPeDataDriveLetter As Char = "I"c
    Private Const WinPeBootVolumeLabel As String = "WinPE_ARCH"
    Private Const WinPeDataVolumeLabel As String = "Images"

    Private _winPeState As WinPeWizardState = WinPeWizardState.Idle
    Private _selectedWinPeArchitecture As String = Nothing
    Private ReadOnly _winPeArchitectures As IReadOnlyList(Of String) = New List(Of String) From {"x64", "arm64"}
    Private ReadOnly _winPeOptionalComponents As New Dictionary(Of String, List(Of String))(StringComparer.OrdinalIgnoreCase) From {
        {"x64", New List(Of String) From {"WinPE-WMI", "WinPE-NetFX", "WinPE-Scripting", "WinPE-PowerShell", "WinPE-StorageWMI", "WinPE-DismCmdlets"}},
        {"arm64", New List(Of String) From {"WinPE-WMI", "WinPE-NetFX", "WinPE-Scripting", "WinPE-PowerShell", "WinPE-HTA"}}
    }
    Private ReadOnly _selectedOptionalComponents As New List(Of String)()
    Private _selectedWinPeLanguage As String = "en-us" ' Default language
    Private _includeDeploymentScripts As Boolean
    Private _wimListBackup As List(Of Object)
    Private _logListBackup As List(Of Object)
    Private _hiddenButtonStates As Dictionary(Of UIElement, Visibility)
    Private _winPeWatcher As FileSystemWatcher
    Private _winPeManifestPollTimer As DispatcherTimer
    Private _lastManifestFileStamp As DateTime?
    Private _lastManifestExists As Boolean = False
    Private _winPeMountDirWatcher As FileSystemWatcher
    Private _isWinPeMountDirEmpty As Boolean = True

    Private ReadOnly Property WinPEMountDir As String
        Get
            Return WinPeMountDirectory
        End Get
    End Property

    Private Shared Function ContainsWhitespace(value As String) As Boolean
        Return Not String.IsNullOrEmpty(value) AndAlso value.Any(AddressOf Char.IsWhiteSpace)
    End Function

    Private Function GetConfiguredMountDirectory() As String
        Return _userSettings.MountRootPath
    End Function

    Private Function EnsureMountDirectory(ByRef mountPath As String, Optional showErrors As Boolean = True) As Boolean
        mountPath = GetConfiguredMountDirectory()
        If String.IsNullOrWhiteSpace(mountPath) Then
            If showErrors Then
                MessageBox.Show("Default mount directory is not configured.", "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
            End If
            Return False
        End If

        Try
            Directory.CreateDirectory(mountPath)
            Return True
        Catch ex As Exception
            If showErrors Then
                MessageBox.Show($"Unable to prepare the mount directory:{Environment.NewLine}{mountPath}{Environment.NewLine}{ex.Message}", "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
            End If
            mountPath = Nothing
            Return False
        End Try
    End Function

    Private Sub ShowMountDebugInfo(arguments As String)
        Debug.WriteLine($"[DISM CMD] {arguments}")
    End Sub

    Private Class LabPeManifestInfo
        Public Property Architecture As String
        Public Property GeneratedOn As Date?
        Public Property OptionalComponents As List(Of String)
        Public Property IncludesDeploymentScripts As Boolean
    End Class

    Private Class WimImageInfo
        Public Property Index As Integer
        Public Property Name As String
        Public Property Description As String
        Public Property Edition As String
        Public Property Architecture As String
        Public Property Build As String
        Public Property SizeBytes As Long?
    End Class

    Private Async Sub MainWindow_Loaded(sender As Object, e As RoutedEventArgs) Handles Me.Loaded
        Me.Title = $"{BaseTitle} v{_updateService.GetCurrentVersion()}"
        SettingsVersionText.Text = $"Current version: {_updateService.GetCurrentVersion()}"
        RealTimeModeToggle.IsChecked = _userSettings.IsRealTimeModeEnabled
        Dim deploymentScriptsToggle = TryCast(FindName("DeploymentScriptsToggle"), Controls.Primitives.ToggleButton)
        If deploymentScriptsToggle IsNot Nothing Then
            deploymentScriptsToggle.IsChecked = _userSettings.IncludeDeploymentScripts
        End If
        MountFolderInput.Text = _userSettings.MountRootPath
        WinPeFolderInput.Text = _userSettings.WinPeRootPath
        EnableDarkTitleBar()
        InitDismIndicators()
        Await SetBingWallpaperAsync()
        AddHandler WimImagesListBox.SelectionChanged, AddressOf WimImagesListBox_SelectionChanged

        ' Check mount directories at startup (both C:\Mount and C:\WinPE\Mount)
        Await CheckAllMountDirectoriesAtStartupAsync()

        Await CheckAndDismountMountedImagesAsync()

        RefreshLabPeManifest()
        StartWinPeFolderWatcher()
        StartWinPEMountDirWatcher()
        UpdateWorkspaceFolderControlsState()

        ShowPreviousUpdateError()
        Await CheckForUpdatesAsync(isManualCheck:=False)
    End Sub

    Private Async Sub CheckForUpdatesButton_Click(sender As Object, e As RoutedEventArgs)
        Await CheckForUpdatesAsync(isManualCheck:=True)
    End Sub

    Private Sub OpenSettingsButton_Click(sender As Object, e As RoutedEventArgs)
        UpdateWorkspaceFolderControlsState()
        MainGrid.IsEnabled = False
        OpenSettingsButton.IsEnabled = False
        SettingsOverlay.Visibility = Visibility.Visible
        CloseSettingsButton.Focus()
    End Sub

    Private Sub CloseSettingsButton_Click(sender As Object, e As RoutedEventArgs)
        CloseSettingsOverlay()
    End Sub

    Private Sub SettingsOverlay_MouseLeftButtonDown(sender As Object, e As MouseButtonEventArgs)
        If ReferenceEquals(e.OriginalSource, SettingsOverlay) Then
            CloseSettingsOverlay()
        End If
    End Sub

    Private Sub CloseSettingsOverlay()
        SettingsOverlay.Visibility = Visibility.Collapsed
        MainGrid.IsEnabled = True
        UpdateWorkspaceFolderControlsState()
        If OpenSettingsButton.IsEnabled Then
            OpenSettingsButton.Focus()
        End If
    End Sub

    Private Sub RealTimeModeToggle_Click(sender As Object, e As RoutedEventArgs)
        Dim previousValue = _userSettings.IsRealTimeModeEnabled
        _userSettings.IsRealTimeModeEnabled = RealTimeModeToggle.IsChecked = True

        Try
            UserSettingsStore.Save(_userSettings)
        Catch ex As Exception
            _userSettings.IsRealTimeModeEnabled = previousValue
            RealTimeModeToggle.IsChecked = previousValue
            MessageBox.Show("The setting could not be saved." & Environment.NewLine & Environment.NewLine & ex.Message,
                            "DISM Lab Settings",
                            MessageBoxButton.OK,
                            MessageBoxImage.Error)
        End Try
    End Sub

    Private Sub BrowseMountFolderButton_Click(sender As Object, e As RoutedEventArgs)
        BrowseForWorkspaceFolder(MountFolderInput, "Select the default DISM mount folder")
    End Sub

    Private Sub BrowseWinPeFolderButton_Click(sender As Object, e As RoutedEventArgs)
        BrowseForWorkspaceFolder(WinPeFolderInput, "Select the WinPE workspace folder")
    End Sub

    Private Sub BrowseForWorkspaceFolder(target As TextBox, description As String)
        Using dialog As New WinForms.FolderBrowserDialog() With {
            .Description = description,
            .SelectedPath = target.Text,
            .ShowNewFolderButton = True
        }
            If dialog.ShowDialog() = WinForms.DialogResult.OK Then
                target.Text = dialog.SelectedPath
                ApplyWorkspaceFolderSettings()
            End If
        End Using
    End Sub

    Private Sub WorkspaceFolderTextBox_LostKeyboardFocus(sender As Object, e As KeyboardFocusChangedEventArgs)
        ApplyWorkspaceFolderSettings()
    End Sub

    Private Sub ApplyWorkspaceFolderSettings()
        Dim mountPath As String = Nothing
        Dim winPePath As String = Nothing
        Dim validationError As String = Nothing

        If Not TryNormalizeWorkspacePath(MountFolderInput.Text, "Mount folder", allowWhitespace:=True, normalizedPath:=mountPath, validationError:=validationError) OrElse
           Not TryNormalizeWorkspacePath(WinPeFolderInput.Text, "WinPE folder", allowWhitespace:=False, normalizedPath:=winPePath, validationError:=validationError) Then
            ShowWorkspaceFolderStatus(validationError, isError:=True)
            Return
        End If

        If PathsOverlap(mountPath, winPePath) Then
            ShowWorkspaceFolderStatus("The Mount and WinPE folders must be separate and cannot contain one another.", isError:=True)
            Return
        End If

        Dim mountChanged = Not String.Equals(mountPath, _userSettings.MountRootPath, StringComparison.OrdinalIgnoreCase)
        Dim winPeChanged = Not String.Equals(winPePath, _userSettings.WinPeRootPath, StringComparison.OrdinalIgnoreCase)
        If Not mountChanged AndAlso Not winPeChanged Then
            MountFolderInput.Text = mountPath
            WinPeFolderInput.Text = winPePath
            ShowWorkspaceFolderStatus(Nothing, isError:=False)
            Return
        End If

        If IsWorkspacePathChangeLocked() Then
            MountFolderInput.Text = _userSettings.MountRootPath
            WinPeFolderInput.Text = _userSettings.WinPeRootPath
            ShowWorkspaceFolderStatus("Folder locations are locked until the active mount or WinPE workflow is completed.", isError:=True)
            UpdateWorkspaceFolderControlsState()
            Return
        End If

        Dim previousMountPath = _userSettings.MountRootPath
        Dim previousWinPePath = _userSettings.WinPeRootPath

        Try
            Directory.CreateDirectory(mountPath)
            Directory.CreateDirectory(winPePath)
            Directory.CreateDirectory(Path.Combine(winPePath, "Mount"))

            If winPeChanged Then
                StopWinPeFolderWatcher()
                StopWinPEMountDirWatcher()
            End If

            _userSettings.MountRootPath = mountPath
            _userSettings.WinPeRootPath = winPePath
            UserSettingsStore.Save(_userSettings)

            MountFolderInput.Text = mountPath
            WinPeFolderInput.Text = winPePath

            If winPeChanged Then
                StartWinPeFolderWatcher()
                StartWinPEMountDirWatcher()
                RefreshLabPeManifest()
            End If

            UpdateMountDirState()
            ShowWorkspaceFolderStatus("Folder locations saved. Existing files were not moved.", isError:=False)
        Catch ex As Exception
            _userSettings.MountRootPath = previousMountPath
            _userSettings.WinPeRootPath = previousWinPePath
            MountFolderInput.Text = previousMountPath
            WinPeFolderInput.Text = previousWinPePath
            StartWinPeFolderWatcher()
            StartWinPEMountDirWatcher()
            ShowWorkspaceFolderStatus("The folder locations could not be saved: " & ex.Message, isError:=True)
        End Try
    End Sub

    Private Shared Function TryNormalizeWorkspacePath(value As String,
                                                       displayName As String,
                                                       allowWhitespace As Boolean,
                                                       ByRef normalizedPath As String,
                                                       ByRef validationError As String) As Boolean
        If String.IsNullOrWhiteSpace(value) Then
            validationError = displayName & " is required."
            Return False
        End If

        Try
            If Not Path.IsPathFullyQualified(value.Trim()) Then
                validationError = displayName & " must be an absolute path."
                Return False
            End If

            normalizedPath = Path.GetFullPath(value.Trim())
            Dim root = Path.GetPathRoot(normalizedPath)
            If normalizedPath.Length > root.Length Then
                normalizedPath = normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            End If

            If Not allowWhitespace AndAlso ContainsWhitespace(normalizedPath) Then
                validationError = "The WinPE folder cannot contain spaces because copype does not support them reliably."
                Return False
            End If

            Return True
        Catch ex As Exception
            validationError = displayName & " is not a valid path: " & ex.Message
            Return False
        End Try
    End Function

    Private Shared Function PathsOverlap(firstPath As String, secondPath As String) As Boolean
        Dim first = firstPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) & Path.DirectorySeparatorChar
        Dim second = secondPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) & Path.DirectorySeparatorChar
        Return first.StartsWith(second, StringComparison.OrdinalIgnoreCase) OrElse
               second.StartsWith(first, StringComparison.OrdinalIgnoreCase)
    End Function

    Private Function IsWorkspacePathChangeLocked() As Boolean
        If _operationInProgress OrElse _isMounted OrElse _winPeState <> WinPeWizardState.Idle Then
            Return True
        End If

        Return DirectoryHasContent(_userSettings.MountRootPath) OrElse
               DirectoryHasContent(Path.Combine(_userSettings.WinPeRootPath, "Mount"))
    End Function

    Private Shared Function DirectoryHasContent(directoryPath As String) As Boolean
        Try
            Return Directory.Exists(directoryPath) AndAlso Directory.EnumerateFileSystemEntries(directoryPath).Any()
        Catch
            Return True
        End Try
    End Function

    Private Sub UpdateWorkspaceFolderControlsState()
        Dim isLocked = IsWorkspacePathChangeLocked()

        If MountFolderInput IsNot Nothing Then MountFolderInput.IsEnabled = Not isLocked
        If WinPeFolderInput IsNot Nothing Then WinPeFolderInput.IsEnabled = Not isLocked
        If MountFolderBrowseButton IsNot Nothing Then MountFolderBrowseButton.IsEnabled = Not isLocked
        If WinPeFolderBrowseButton IsNot Nothing Then WinPeFolderBrowseButton.IsEnabled = Not isLocked

        If OpenSettingsButton IsNot Nothing AndAlso SettingsOverlay.Visibility <> Visibility.Visible Then
            OpenSettingsButton.IsEnabled = Not isLocked
        End If

        If isLocked Then
            ShowWorkspaceFolderStatus("Folder locations are locked until the active mount or WinPE workflow is completed.", isError:=False)
        ElseIf WorkspaceFolderStatus IsNot Nothing AndAlso
               WorkspaceFolderStatus.Text.StartsWith("Folder locations are locked", StringComparison.Ordinal) Then
            ShowWorkspaceFolderStatus(Nothing, isError:=False)
        End If
    End Sub

    Private Sub ShowWorkspaceFolderStatus(message As String, isError As Boolean)
        If WorkspaceFolderStatus Is Nothing Then
            Return
        End If

        WorkspaceFolderStatus.Text = If(message, String.Empty)
        WorkspaceFolderStatus.Foreground = New SolidColorBrush(If(isError, Colors.OrangeRed, Color.FromRgb(&HFF, &HC1, &H7)))
        WorkspaceFolderStatus.Visibility = If(String.IsNullOrWhiteSpace(message), Visibility.Collapsed, Visibility.Visible)
    End Sub

    Private Sub DeploymentScriptsToggle_Click(sender As Object, e As RoutedEventArgs)
        Dim deploymentScriptsToggle = TryCast(sender, Controls.Primitives.ToggleButton)
        If deploymentScriptsToggle Is Nothing Then
            Return
        End If

        Dim previousValue = _userSettings.IncludeDeploymentScripts
        _userSettings.IncludeDeploymentScripts = deploymentScriptsToggle.IsChecked = True

        Try
            UserSettingsStore.Save(_userSettings)
        Catch ex As Exception
            _userSettings.IncludeDeploymentScripts = previousValue
            deploymentScriptsToggle.IsChecked = previousValue
            MessageBox.Show("The setting could not be saved." & Environment.NewLine & Environment.NewLine & ex.Message,
                            "DISM Lab Settings",
                            MessageBoxButton.OK,
                            MessageBoxImage.Error)
        End Try
    End Sub

    Private Async Function CheckForUpdatesAsync(isManualCheck As Boolean) As Task
        If _updateCheckInProgress Then
            If isManualCheck Then
                MessageBox.Show("An update check is already in progress.", "DISM Lab Update", MessageBoxButton.OK, MessageBoxImage.Information)
            End If
            Return
        End If

        _updateCheckInProgress = True
        CheckForUpdatesButton.IsEnabled = False
        Dim installationRequested = False

        Try
            Dim update = Await _updateService.CheckForUpdateAsync(CancellationToken.None)
            If update Is Nothing Then
                If isManualCheck Then
                    MessageBox.Show($"DISM Lab v{_updateService.GetCurrentVersion()} is the latest version.", "No Updates Available", MessageBoxButton.OK, MessageBoxImage.Information)
                End If
                Return
            End If

            Dim prompt = $"DISM Lab v{update.LatestVersion} is available. You are currently running v{update.CurrentVersion}." &
                         Environment.NewLine & Environment.NewLine &
                         FormatReleaseNotes(update.Release.Body) &
                         Environment.NewLine & Environment.NewLine &
                         "Download and install this update now?"
            Dim choice = MessageBox.Show(prompt, "DISM Lab Update Available", MessageBoxButton.YesNo, MessageBoxImage.Information)
            If choice <> MessageBoxResult.Yes Then
                Return
            End If
            installationRequested = True

            If _operationInProgress OrElse Volatile.Read(_activeProcessCount) > 0 Then
                MessageBox.Show("An update cannot be installed while a DISM operation is active. Finish the operation and check again.", "DISM Lab Update", MessageBoxButton.OK, MessageBoxImage.Warning)
                Return
            End If

            Dim progress = New Progress(Of String)(Sub(status)
                                                       MountSizeProgressText.Text = "Application Update"
                                                       MountSizeProgressText.Visibility = Visibility.Visible
                                                       MountSizeProgressTextDetail.Text = status
                                                       MountSizeProgressTextDetail.Visibility = Visibility.Visible
                                                   End Sub)
            Dim stagedUpdate = Await _updateService.DownloadAndStageAsync(update, progress, CancellationToken.None)
            MountSizeProgressTextDetail.Text = "Restarting to apply update..."
            _updateService.LaunchStagedUpdate(stagedUpdate, AppContext.BaseDirectory)
            Application.Current.Shutdown()
        Catch ex As Exception
            If isManualCheck OrElse installationRequested Then
                MessageBox.Show("The update could not be completed." & Environment.NewLine & Environment.NewLine & ex.Message,
                                "DISM Lab Update",
                                MessageBoxButton.OK,
                                MessageBoxImage.Error)
            End If
        Finally
            _updateCheckInProgress = False
            If CheckForUpdatesButton IsNot Nothing Then
                CheckForUpdatesButton.IsEnabled = True
            End If
        End Try
    End Function

    Private Shared Function FormatReleaseNotes(releaseBody As String) As String
        If String.IsNullOrWhiteSpace(releaseBody) Then
            Return "NEW FEATURES" & Environment.NewLine & "No new features listed." &
                   Environment.NewLine & Environment.NewLine &
                   "BUG FIXES" & Environment.NewLine & "No bug fixes listed."
        End If

        Return releaseBody.Trim().
            Replace("## New Features", "NEW FEATURES", StringComparison.OrdinalIgnoreCase).
            Replace("## Bug Fixes", "BUG FIXES", StringComparison.OrdinalIgnoreCase).
            Replace("## Other Changes", "OTHER CHANGES", StringComparison.OrdinalIgnoreCase)
    End Function

    Private Shared Sub ShowPreviousUpdateError()
        Dim errorPath = Path.Combine(AppStorageRoot, "update-error.txt")
        If Not File.Exists(errorPath) Then
            Return
        End If

        Try
            Dim details = File.ReadAllText(errorPath)
            File.Delete(errorPath)
            MessageBox.Show("The previous update could not be applied and the prior version was restored." &
                            Environment.NewLine & Environment.NewLine & details,
                            "DISM Lab Update",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning)
        Catch
        End Try
    End Sub

    Private Sub MainWindow_KeyDown(sender As Object, e As KeyEventArgs) Handles Me.KeyDown
        If e.Key = Key.Escape AndAlso SettingsOverlay.Visibility = Visibility.Visible Then
            CloseSettingsOverlay()
            e.Handled = True
            Return
        End If

        If e.Key = Key.Delete Then
            DeleteEntryButton_Click(Nothing, New RoutedEventArgs())
        End If

        ' Hidden test shortcut: Ctrl+Shift+A to test ADK installation dialog
        If e.Key = Key.A AndAlso Keyboard.Modifiers = (ModifierKeys.Control Or ModifierKeys.Shift) Then
            TestAdkInstallationDialog()
        End If
    End Sub

    ' Hidden test method to show ADK installation dialog
    Private Sub TestAdkInstallationDialog()
        Dim adkDialog As New AdkInstallationWindow With {
            .Owner = Me
        }

        ' Subscribe to status updates
        AddHandler adkDialog.StatusChanged, Sub(header As String, detail As String)
                                                ' Update main window status displays
                                                Dispatcher.InvokeAsync(Sub()
                                                                           If MountSizeProgressText IsNot Nothing Then
                                                                               MountSizeProgressText.Text = header
                                                                               MountSizeProgressText.Visibility = Visibility.Visible
                                                                           End If
                                                                           If MountSizeProgressTextDetail IsNot Nothing Then
                                                                               MountSizeProgressTextDetail.Text = detail
                                                                               MountSizeProgressTextDetail.Visibility = Visibility.Visible
                                                                           End If
                                                                       End Sub)
                                            End Sub

        ' ✅ Subscribe to DISM indicator events
        AddHandler adkDialog.DismIndicatorStart, Sub() StartDismIndicator()
        AddHandler adkDialog.DismIndicatorStop, Sub() StopDismIndicator()

        Dim dialogResult = adkDialog.ShowDialog()

        If adkDialog.InstallationSuccessful Then
            ' Show success with green color
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
                MountSizeProgressText.Text = "Installation Complete"
            End If
            If MountSizeProgressTextDetail IsNot Nothing Then
                MountSizeProgressTextDetail.Text = "Windows ADK and PE Add-on installed successfully"
            End If

            MessageBox.Show(
                "ADK installation test completed successfully!" & Environment.NewLine &
                "(This was a test - no actual installation was needed)",
                "Test Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information)

            ' Reset status displays after a delay
            Task.Delay(3000).ContinueWith(Sub(t)
                                              Dispatcher.InvokeAsync(Sub()
                                                                         If MountSizeProgressText IsNot Nothing Then
                                                                             MountSizeProgressText.Foreground = New SolidColorBrush(Color.FromRgb(&HCC, &HCC, &HCC))
                                                                             MountSizeProgressText.Text = " "
                                                                             MountSizeProgressText.Visibility = Visibility.Collapsed
                                                                         End If
                                                                         If MountSizeProgressTextDetail IsNot Nothing Then
                                                                             MountSizeProgressTextDetail.Text = ""
                                                                             MountSizeProgressTextDetail.Visibility = Visibility.Collapsed
                                                                         End If
                                                                     End Sub)
                                          End Sub)
        ElseIf adkDialog.InstallationCancelled Then
            ' Reset status displays
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Text = "Installation Cancelled"
            End If
            If MountSizeProgressTextDetail IsNot Nothing Then
                MountSizeProgressTextDetail.Text = "ADK installation was not completed"
            End If

            MessageBox.Show(
                "ADK installation test was cancelled.",
                "Test Cancelled",
                MessageBoxButton.OK,
                MessageBoxImage.Information)

            ' Hide after delay
            Task.Delay(3000).ContinueWith(Sub(t)
                                              Dispatcher.InvokeAsync(Sub()
                                                                         If MountSizeProgressText IsNot Nothing Then
                                                                             MountSizeProgressText.Text = " "
                                                                             MountSizeProgressText.Visibility = Visibility.Collapsed
                                                                         End If
                                                                         If MountSizeProgressTextDetail IsNot Nothing Then
                                                                             MountSizeProgressTextDetail.Text = ""
                                                                             MountSizeProgressTextDetail.Visibility = Visibility.Collapsed
                                                                         End If
                                                                     End Sub)
                                          End Sub)
        End If
    End Sub

    ' Enhanced method: Check all critical mount directories at startup
    Private Async Function CheckAllMountDirectoriesAtStartupAsync() As Task
        ' Check C:\Mount first
        Await CheckMountDirectoryAtStartupAsync()

        ' Check C:\WinPE\Mount for corrupted state
        Await CheckWinPEMountDirectoryAtStartupAsync()
    End Function

    ' Check WinPE mount directory and optionally recreate WinPE folder if corrupted
    Private Async Function CheckWinPEMountDirectoryAtStartupAsync() As Task
        Try
            ' Check if WinPE mount directory exists and has content
            If Not Directory.Exists(WinPeMountDirectory) Then
                Return
            End If

            If IsDirectoryEmpty(WinPeMountDirectory) Then
                Return
            End If

            ' WinPE mount directory is not empty - potential corruption or mounted image
            Dim initialSize As Long = 0
            Try
                initialSize = Await Task.Run(Function() GetDirectorySize(WinPeMountDirectory))
            Catch
            End Try

            Dim prompt = $"WinPE mount directory is not empty:{Environment.NewLine}" &
                         $"Path: {WinPeMountDirectory}{Environment.NewLine}" &
                         If(initialSize > 0, $"Current size: {FormatBytes(initialSize)}{Environment.NewLine}", "") &
                         $"{Environment.NewLine}This may indicate:" &
                         $"{Environment.NewLine}- A mounted image that wasn't properly unmounted" &
                         $"{Environment.NewLine}- Corruption from high activity or system crash" &
                         $"{Environment.NewLine}{Environment.NewLine}Choose cleanup method:" &
                         $"{Environment.NewLine}• YES = Try DISM cleanup (Unmount + Cleanup-Mountpoints)" &
                         $"{Environment.NewLine}• NO = Delete entire WinPE folder and recreate (nuclear option)" &
                         $"{Environment.NewLine}• CANCEL = Leave as is"

            Dim resp = MessageBox.Show(prompt, "WinPE Mount Directory Requires Cleanup",
                                       MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Yes)

            If resp = MessageBoxResult.Cancel Then
                ' ✅ User chose to leave as-is - ensure UI reflects the non-empty state
                CheckWinPEMountDirState()
                UpdateWinPEUiState()
                Return
            End If

            DisableAllControls()

            Try
                If resp = MessageBoxResult.Yes Then
                    ' Option 1: Try DISM cleanup
                    _expectedMountSizeBytes = initialSize
                    PrepareStartupCleanupProgressUi(initialSize)

                    _mountMonitorCts = New CancellationTokenSource()
                    Dim monitorTask = MonitorUnmountDirAsync(WinPeMountDirectory, _mountMonitorCts.Token)

                    ' Attempt unmount with discard
                    Dim unmountArguments = $"/Unmount-Image /MountDir:""{WinPeMountDirectory}"" /Discard"
                    Await RunUnmountWithLockRecoveryAsync(WinPeMountDirectory, unmountArguments)

                    ' Cleanup mountpoints
                    Await RunDismSimpleAsync(" /Cleanup-Mountpoints")

                    _mountMonitorCts.Cancel()
                    Try
                        Await Task.WhenAny(monitorTask, Task.Delay(MonitorCancellationTimeoutMs))
                    Catch
                    End Try

                    ' Verify cleanup success
                    If Not IsDirectoryEmpty(WinPeMountDirectory) Then
                        Dim retry = MessageBox.Show(
                            $"DISM cleanup incomplete. WinPE mount directory still has content.{Environment.NewLine}{Environment.NewLine}" &
                            $"Delete entire WinPE folder ({WinPeRootDirectory}) and start fresh?{Environment.NewLine}{Environment.NewLine}" &
                            "This is a more aggressive approach but ensures a clean slate.",
                            "Cleanup Failed - Nuclear Option?",
                            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)

                        If retry = MessageBoxResult.Yes Then
                            Await DeleteAndRecreateWinPEFolderAsync()
                        Else
                            ' ✅ User declined nuclear option - ensure UI reflects the non-empty state
                            CheckWinPEMountDirState()
                            UpdateWinPEUiState()
                        End If
                    Else
                        If MountSizeProgressText IsNot Nothing Then
                            MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
                        End If
                        Await Task.Delay(SuccessDisplayDelayMs)
                    End If

                ElseIf resp = MessageBoxResult.No Then
                    ' Option 2: Delete entire WinPE folder and recreate
                    Await DeleteAndRecreateWinPEFolderAsync()
                End If

                If MountSizeProgressText IsNot Nothing Then
                    MountSizeProgressText.Foreground = New SolidColorBrush(Color.FromRgb(&HCC, &HCC, &HCC))
                End If

                ResetMountProgressUi()

            Finally
                EnableAllControls()
            End Try

        Catch ex As Exception
            Debug.WriteLine($"Error checking WinPE mount directory: {ex.Message}")
            MessageBox.Show($"Error during WinPE mount directory check:{Environment.NewLine}{ex.Message}",
                           "Error", MessageBoxButton.OK, MessageBoxImage.Error)
        End Try
    End Function

    ' Nuclear option: Delete and recreate entire WinPE folder
    Private Async Function DeleteAndRecreateWinPEFolderAsync() As Task
        Try
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Text = "Deleting WinPE folder..."
                MountSizeProgressText.Visibility = Visibility.Visible
            End If

            ' Stop file watcher
            StopWinPeFolderWatcher()

            ' Delete the entire WinPE folder with robust handling
            Dim deleted = Await DeleteDirectoryRobustAsync(WinPeRootDirectory)

            If Not deleted Then
                MessageBox.Show($"Unable to delete WinPE folder. Some files may be in use or require manual removal.{Environment.NewLine}{Environment.NewLine}" &
                               $"Path: {WinPeRootDirectory}",
                               "Deletion Failed", MessageBoxButton.OK, MessageBoxImage.Warning)

                ' ✅ Update mount directory state so buttons reflect the actual state
                CheckWinPEMountDirState()
                UpdateWinPEUiState()
                Return
            End If

            ' Recreate clean directory structure
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Text = "Recreating WinPE directories..."
            End If

            EnsureWinPeDirectories()

            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Text = "Complete"
                MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
            End If

            Await Task.Delay(SuccessDisplayDelayMs)

            ' Restart file watcher
            StartWinPeFolderWatcher()
            RefreshLabPeManifest()

            MessageBox.Show($"WinPE folder successfully recreated at:{Environment.NewLine}{WinPeRootDirectory}{Environment.NewLine}{Environment.NewLine}" &
                           "You can now create a new WinPE environment.",
                           "WinPE Folder Recreated", MessageBoxButton.OK, MessageBoxImage.Information)

        Catch ex As Exception
            MessageBox.Show($"Failed to delete/recreate WinPE folder:{Environment.NewLine}{ex.Message}{Environment.NewLine}{Environment.NewLine}" &
                           $"You may need to manually delete: {WinPeRootDirectory}",
                           "Error", MessageBoxButton.OK, MessageBoxImage.Error)
        End Try
    End Function

    ' Robust directory deletion with attribute removal, ownership, and fallback methods
    Private Async Function DeleteDirectoryRobustAsync(directoryPath As String) As Task(Of Boolean)
        If Not Directory.Exists(directoryPath) Then
            Return True
        End If

        Try
            ' Method 1: Try simple deletion with attribute clearing
            Dim simpleSuccess = Await Task.Run(Function() TryDeleteDirectoryWithAttributes(directoryPath))
            If simpleSuccess Then
                Debug.WriteLine($"Successfully deleted directory using simple method: {directoryPath}")
                Return True
            End If

            ' Method 2: Use takeown and icacls to take ownership and grant permissions
            Debug.WriteLine($"Simple deletion failed, attempting takeown/icacls method for: {directoryPath}")
            Dim ownershipSuccess = Await TryDeleteWithOwnershipAsync(directoryPath)
            If ownershipSuccess Then
                Debug.WriteLine($"Successfully deleted directory using takeown/icacls: {directoryPath}")
                Return True
            End If

            ' Method 3: Use PowerShell Remove-Item with force
            Debug.WriteLine($"Takeown/icacls failed, attempting PowerShell method for: {directoryPath}")
            Dim psSuccess = Await TryDeleteWithPowerShellAsync(directoryPath)
            If psSuccess Then
                Debug.WriteLine($"Successfully deleted directory using PowerShell: {directoryPath}")
                Return True
            End If

            ' All methods failed
            Debug.WriteLine($"All deletion methods failed for: {directoryPath}")
            Return False

        Catch ex As Exception
            Debug.WriteLine($"Exception during robust directory deletion: {ex.Message}")
            Return False
        End Try
    End Function

    ' Try to delete directory by removing attributes first
    Private Function TryDeleteDirectoryWithAttributes(directoryPath As String) As Boolean
        Try
            ' Remove attributes from all files first
            For Each filePath In Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories)
                Try
                    Dim attrs = File.GetAttributes(filePath)
                    If (attrs And FileAttributes.ReadOnly) = FileAttributes.ReadOnly OrElse
                       (attrs And FileAttributes.Hidden) = FileAttributes.Hidden OrElse
                       (attrs And FileAttributes.System) = FileAttributes.System Then
                        ' Remove problematic attributes
                        File.SetAttributes(filePath, FileAttributes.Normal)
                    End If
                Catch ex As Exception
                    Debug.WriteLine($"Failed to clear attributes for file {filePath}: {ex.Message}")
                    ' Continue trying other files
                End Try
            Next

            ' Remove attributes from all directories
            For Each dirPath In Directory.EnumerateDirectories(directoryPath, "*", SearchOption.AllDirectories)
                Try
                    Dim dirInfo = New DirectoryInfo(dirPath)
                    Dim attrs = dirInfo.Attributes
                    If (attrs And FileAttributes.ReadOnly) = FileAttributes.ReadOnly OrElse
                       (attrs And FileAttributes.Hidden) = FileAttributes.Hidden OrElse
                       (attrs And FileAttributes.System) = FileAttributes.System Then
                        dirInfo.Attributes = FileAttributes.Normal
                    End If
                Catch ex As Exception
                    Debug.WriteLine($"Failed to clear attributes for directory {dirPath}: {ex.Message}")
                End Try
            Next

            ' Now try to delete
            Directory.Delete(directoryPath, recursive:=True)
            Thread.Sleep(500)
            Return Not Directory.Exists(directoryPath)

        Catch ex As Exception
            Debug.WriteLine($"TryDeleteDirectoryWithAttributes failed: {ex.Message}")
            Return False
        End Try
    End Function

    ' Try to delete using takeown and icacls
    Private Async Function TryDeleteWithOwnershipAsync(directoryPath As String) As Task(Of Boolean)
        Try
            ' Take ownership recursively
            Dim takeownArgs = $"/F ""{directoryPath}"" /R /D Y"
            Dim takeownResult = Await RunCommandAsync("takeown.exe", takeownArgs)

            If takeownResult.ExitCode <> 0 Then
                Debug.WriteLine($"Takeown failed: {takeownResult.StdErr}")
            End If

            ' Grant full control to current user recursively
            Dim currentUser = WindowsIdentity.GetCurrent()?.Name
            If String.IsNullOrEmpty(currentUser) Then
                currentUser = Environment.UserName
            End If

            Dim icaclsArgs = $"""{directoryPath}"" /grant ""{currentUser}"":(OI)(CI)F /T /C /Q"
            Dim icaclsResult = Await RunCommandAsync("icacls.exe", icaclsArgs)

            If icaclsResult.ExitCode <> 0 Then
                Debug.WriteLine($"Icacls failed: {icaclsResult.StdErr}")
            End If

            ' Wait a moment for permissions to propagate
            Await Task.Delay(500)

            ' Try deletion with attributes cleared
            Return Await Task.Run(Function() TryDeleteDirectoryWithAttributes(directoryPath))

        Catch ex As Exception
            Debug.WriteLine($"TryDeleteWithOwnershipAsync failed: {ex.Message}")
            Return False
        End Try
    End Function

    ' Try to delete using PowerShell Remove-Item
    Private Async Function TryDeleteWithPowerShellAsync(directoryPath As String) As Task(Of Boolean)
        Try
            Dim psCommand = $"-NoProfile -NonInteractive -Command ""Remove-Item -Path '{directoryPath}' -Recurse -Force -ErrorAction SilentlyContinue"""
            Dim result = Await RunCommandAsync("powershell.exe", psCommand)

            ' Wait for filesystem to catch up
            Await Task.Delay(1000)

            Return Not Directory.Exists(directoryPath)

        Catch ex As Exception
            Debug.WriteLine($"TryDeleteWithPowerShellAsync failed: {ex.Message}")
            Return False
        End Try
    End Function

    ' New method: Check mount directory at startup with size monitoring
    Private Async Function CheckMountDirectoryAtStartupAsync() As Task
        Dim mountPath As String = Nothing
        If Not EnsureMountDirectory(mountPath, showErrors:=False) Then
            Return
        End If

        If Not IsDirectoryEmpty(mountPath) Then
            Dim initialSize As Long = 0
            Try
                initialSize = Await Task.Run(Function() GetDirectorySize(mountPath))
            Catch
            End Try

            Dim prompt = "Mount directory is not empty." & Environment.NewLine &
                         If(initialSize > 0, $"Current size: {FormatBytes(initialSize)}" & Environment.NewLine, "") &
                         "Attempt /Unmount-Image /Discard then /Cleanup-Mountpoints automatically?" & Environment.NewLine &
                         "Yes = Try discard + cleanup" & Environment.NewLine &
                         "No = Leave as is"
            Dim resp = MessageBox.Show(prompt, "Mount Directory Not Empty", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)

            If resp = MessageBoxResult.Yes Then
                DisableAllControls() ' ✅ Disable during startup cleanup







                Try
                    _expectedMountSizeBytes = initialSize
                    PrepareStartupCleanupProgressUi(initialSize)

                    _mountMonitorCts = New CancellationTokenSource()
                    Dim monitorTask = MonitorUnmountDirAsync(mountPath, _mountMonitorCts.Token)

                    Dim unmountArguments = $"/Unmount-Image /MountDir:""{mountPath}"" /Discard"
                    Await RunUnmountWithLockRecoveryAsync(mountPath, unmountArguments)

                    _mountMonitorCts.Cancel()
                    Try
                    Catch
                    End Try

                    If Not IsDirectoryEmpty(mountPath) Then
                        MessageBox.Show("Directory still not empty. Manual cleanup may be required.", "DISM", MessageBoxButton.OK, MessageBoxImage.Warning)
                    Else
                        If MountSizeProgressText IsNot Nothing Then
                            MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
                        End If
                        Await Task.Delay(3000)
                    End If

                    If MountSizeProgressText IsNot Nothing Then
                        MountSizeProgressText.Foreground = New SolidColorBrush(Color.FromRgb(&HCC, &HCC, &HCC))
                    End If

                    ResetMountProgressUi()
                Finally
                    EnableAllControls() ' ✅ Re-enable after cleanup
                End Try
            End If
        End If

        UpdateMountDirState()
    End Function

    ' HELPER: Reset debouncing state when starting new operation
    Private Sub ResetProgressTracking()
        _lastReportedBytes = -1
        _lastReportedPercentage = -1
    End Sub

    ' HELPER: Set progress text with null checks and visibility management
    Private Sub SetProgressText(header As String, detail As String, Optional visibility As Visibility = Visibility.Visible)
        If MountSizeProgressText IsNot Nothing Then
            MountSizeProgressText.Text = header
            MountSizeProgressText.Visibility = visibility
        End If

        If MountSizeProgressTextDetail IsNot Nothing Then
            MountSizeProgressTextDetail.Text = detail
            MountSizeProgressTextDetail.Visibility = visibility
        End If
    End Sub

    ' Prepare UI for startup cleanup progress (countdown)
    Private Sub PrepareStartupCleanupProgressUi(initialSize As Long)
        ResetProgressTracking()

        Dim sizeStr = If(initialSize > 0, FormatBytes(initialSize), "Unknown")
        SetProgressText("0%", $"{sizeStr} / {sizeStr}")
    End Sub

    Private Sub MainWindow_Closed(sender As Object, e As EventArgs) Handles Me.Closed
        _dismBlinkTimer?.Stop()
        _mountMonitorCts?.Cancel()
        StopWinPeFolderWatcher()
        StopWinPEMountDirWatcher()
        _dismOpLock.Dispose()
    End Sub

    Private Sub InitDismIndicators()
        If _dismBlinkTimer Is Nothing Then
            _dismBlinkTimer = New DispatcherTimer(TimeSpan.FromMilliseconds(120),
                                                  DispatcherPriority.Background,
                                                  AddressOf DismBlinkTick,
                                                  Dispatcher.CurrentDispatcher)
        End If
        UpdateDismLightOff()
    End Sub

    Private Sub DismBlinkTick(sender As Object, e As EventArgs)
        If Not _dismActive Then Return
        Dim sample = _rand.NextDouble()
        If sample < 0.55 Then
            DismActivityLight.Fill = New SolidColorBrush(Color.FromRgb(0, 220, 120))
            DismActivityLight.Effect = New DropShadowEffect With {
                .Color = Colors.Lime,
                .BlurRadius = 8,
                .ShadowDepth = 0,
                .Opacity = 0.75
            }
        ElseIf sample < 0.8 Then
            UpdateDismLightDim()
        Else
            UpdateDismLightOff()
        End If
    End Sub

    Private Sub StartDismIndicator()
        _dismActive = True
        If _dismBlinkTimer IsNot Nothing AndAlso Not _dismBlinkTimer.IsEnabled Then
            _dismBlinkTimer.Start()
        End If
    End Sub

    Private Sub StopDismIndicator()
        _dismActive = False
        _dismBlinkTimer?.Stop()
        UpdateDismLightOff()
    End Sub

    Private Sub UpdateDismLightOff()
        DismActivityLight.Fill = New SolidColorBrush(Color.FromRgb(50, 50, 50))
        DismActivityLight.Effect = Nothing
    End Sub

    Private Sub UpdateDismLightDim()
        DismActivityLight.Fill = New SolidColorBrush(Color.FromRgb(25, 80, 55))
        DismActivityLight.Effect = Nothing
    End Sub

    Private Async Function SetBingWallpaperAsync(Optional ct As CancellationToken = Nothing) As Task
        If Not Await IsInternetAvailableAsync(ct) Then Return
        Const xmlUrl As String = "https://www.bing.com/HPImageArchive.aspx?format=xml&idx=0&n=1&mkt=en-US"
        Dim xmlContent As String
        Try
            Using resp = Await httpClient.GetAsync(xmlUrl, ct)
                resp.EnsureSuccessStatusCode()
                xmlContent = Await resp.Content.ReadAsStringAsync(ct)
            End Using
        Catch
            Return
        End Try

        Dim doc As XDocument
        Try
            doc = XDocument.Parse(xmlContent)
        Catch
            Return
        End Try

        Dim imageElement = doc.Root?.Element("image")
        If imageElement Is Nothing Then Return

        Dim relativeUrl = imageElement.Element("url")?.Value
        If String.IsNullOrWhiteSpace(relativeUrl) Then Return

        Dim fullImageUrl = If(relativeUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase),
                              relativeUrl,
                              "https://www.bing.com" & relativeUrl)

        Dim imageBytes As Byte()
        Try
            imageBytes = Await httpClient.GetByteArrayAsync(fullImageUrl, ct)
        Catch
            Return
        End Try

        Dim bmp As New BitmapImage()
        Try
            Using ms As New MemoryStream(imageBytes)
                bmp.BeginInit()
                bmp.CacheOption = BitmapCacheOption.OnLoad
                bmp.StreamSource = ms
                bmp.EndInit()
                bmp.Freeze()
            End Using
        Catch
            Return
        End Try

        Me.Background = New ImageBrush(bmp) With {.Stretch = Stretch.UniformToFill, .AlignmentX = AlignmentX.Center, .AlignmentY = AlignmentY.Center}

        Dim headline = imageElement.Element("headline")?.Value
        Dim copyright = imageElement.Element("copyright")?.Value

        Await Dispatcher.InvokeAsync(Sub()
                                         HeadingTextBlock.Text = If(String.IsNullOrWhiteSpace(headline), "Description", headline)
                                         CopyrightTextBlock.Text = If(String.IsNullOrWhiteSpace(copyright), "Detail", copyright)
                                     End Sub)
    End Function

    Private Shared Async Function IsInternetAvailableAsync(Optional ct As CancellationToken = Nothing) As Task(Of Boolean)
        Try
            Using resp = Await httpClient.GetAsync("https://www.bing.com", HttpCompletionOption.ResponseHeadersRead, ct)
                Return resp.IsSuccessStatusCode
            End Using
        Catch
            Return False
        End Try
    End Function

    Private Async Sub SelectWimButton_Click(sender As Object, e As RoutedEventArgs)
        If _operationInProgress Then
            MessageBox.Show("Please wait for the current operation to complete.", "Operation In Progress", MessageBoxButton.OK, MessageBoxImage.Information)
            Return
        End If

        Dim dlg As New OpenFileDialog() With {
            .Filter = "Windows Images (*.wim;*.esd;*.ffu)|*.wim;*.esd;*.ffu|WIM Images (*.wim)|*.wim|ESD Images (*.esd)|*.esd|FFU Images (*.ffu)|*.ffu",
            .Title = "Select Windows Image",
            .CheckFileExists = True,
            .Multiselect = False
        }

        If dlg.ShowDialog() = True Then
            DisableAllControls()

            Try
                _wimPath = dlg.FileName
                UpdateWindowTitle()
                WimImagesListBox.Visibility = Visibility.Visible
                _imageSizes.Clear()
                _wimImageMetadata.Clear()
                Await LoadWimInfoAsync()
                RestoreMountButtonState()
            Finally
                EnableAllControls()
            End Try
        End If
    End Sub

    Private Async Function LoadWimInfoAsync() As Task
        WimImagesListBox.Items.Clear()
        If WimImagesListBox IsNot Nothing Then
            WimImagesListBox.SelectionMode = SelectionMode.Single
        End If
        If String.IsNullOrEmpty(_wimPath) Then
            WimImagesListBox.Visibility = Visibility.Collapsed
            Return
        End If
        If Not IsAdministrator() Then
            WimImagesListBox.Items.Add("Elevation required. Please run as Administrator.")
            Return
        End If

        Dim output As String = ""
        Try
            Dim arguments = $"/Get-ImageInfo /ImageFile:""{_wimPath}"""
            Dim result = Await RunDismSimpleAsync(arguments)
            output = result.StdOut

            If result.ExitCode <> 0 AndAlso Not String.IsNullOrWhiteSpace(result.StdErr) Then
                output &= Environment.NewLine & result.StdErr
            End If
        Catch ex As Exception
            WimImagesListBox.Items.Add("Error running DISM: " & ex.Message)
        End Try

        If String.IsNullOrWhiteSpace(output) Then
            WimImagesListBox.Items.Add("No output.")
            Return
        End If

        ParseAndPopulateWimInfo(output)
    End Function

    Private Shared Function IsAdministrator() As Boolean
        Try
            Dim wi = WindowsIdentity.GetCurrent()
            Dim wp = New WindowsPrincipal(wi)
            Return wp.IsInRole(WindowsBuiltInRole.Administrator)
        Catch
            Return False
        End Try
    End Function

    Private Sub ParseAndPopulateWimInfo(raw As String)
        Dim lines = raw.Split({ControlChars.Cr, ControlChars.Lf}, StringSplitOptions.RemoveEmptyEntries)
        Dim currentIndex As Integer? = Nothing
        Dim currentName As String = Nothing
        Dim currentDesc As String = Nothing
        Dim currentSize As Long? = Nothing

        For Each ln In lines
            Dim line = ln.Trim()
            Dim mIdx = IndexLineRegex.Match(line)
            If mIdx.Success Then
                CommitCurrent(currentIndex, currentName, currentDesc, currentSize)
                currentIndex = Integer.Parse(mIdx.Groups(1).Value)
                currentName = Nothing
                currentDesc = Nothing
                currentSize = Nothing
                Continue For
            End If
            Dim mName = NameLineRegex.Match(line)
            If mName.Success Then
                currentName = mName.Groups(1).Value.Trim()
                Continue For
            End If
            Dim mDesc = DescLineRegex.Match(line)
            If mDesc.Success Then
                currentDesc = mDesc.Groups(1).Value.Trim()
                Continue For
            End If
            Dim mSize = SizeLineRegex.Match(line)
            If mSize.Success Then
                Dim rawSize = mSize.Groups(1).Value.Replace(",", "")
                Dim val As Long
                If Long.TryParse(rawSize, val) Then
                    currentSize = val
                End If
                Continue For
            End If
        Next
        CommitCurrent(currentIndex, currentName, currentDesc, currentSize)

        If WimImagesListBox.Items.Count = 0 Then
            WimImagesListBox.Items.Add("No image indexes found.")
        End If
    End Sub

    Private Sub CommitCurrent(idx As Integer?, name As String, desc As String, sizeBytes As Long?)
        If idx.HasValue AndAlso Not String.IsNullOrWhiteSpace(name) Then
            Dim metadata As New WimImageInfo With {
                .Index = idx.Value,
                .Name = name,
                .Description = desc,
                .SizeBytes = sizeBytes
            }
            _wimImageMetadata(idx.Value) = metadata

            Dim display = $"Index {idx.Value}: {name}" &
                          If(Not String.IsNullOrWhiteSpace(desc) AndAlso desc <> name, $" - {desc}", "") &
                          If(sizeBytes.HasValue, $" ({FormatBytes(sizeBytes.Value)})", "")

            ' Create ListBoxItem with Tag for consistent selection handling
            Dim item As New ListBoxItem With {
                .Content = display,
                .Tag = idx.Value
            }
            WimImagesListBox.Items.Add(item)

            If sizeBytes.HasValue Then
                _imageSizes(idx.Value) = sizeBytes.Value
            End If
        End If
    End Sub

    Private Sub SetActionButtonsEnabled(enabled As Boolean)
        If MountActionButton IsNot Nothing Then MountActionButton.IsEnabled = enabled
        If ExportImageButton IsNot Nothing Then ExportImageButton.IsEnabled = enabled
        If ExportDriversButton IsNot Nothing Then ExportDriversButton.IsEnabled = enabled
        If AddDriversButton IsNot Nothing Then AddDriversButton.IsEnabled = enabled
        If ApplyUpdatesButton IsNot Nothing Then ApplyUpdatesButton.IsEnabled = enabled
        If UnmountActionButton IsNot Nothing Then UnmountActionButton.IsEnabled = enabled
        If OpenMountFolderButton IsNot Nothing Then OpenMountFolderButton.IsEnabled = enabled
        If BuildWimFromSwmButton IsNot Nothing Then BuildWimFromSwmButton.IsEnabled = enabled
    End Sub

    Private Sub EnterProcessBusyState()
        Dim newCount = Interlocked.Increment(_activeProcessCount)
        If newCount = 1 Then
            Dispatcher.InvokeAsync(Sub() UpdateProcessBoundControls(isBusy:=True), DispatcherPriority.Background)
        End If
    End Sub

    Private Sub ExitProcessBusyState()
        Dim newCount = Interlocked.Decrement(_activeProcessCount)
        If newCount <= 0 Then
            Dispatcher.InvokeAsync(Sub() UpdateProcessBoundControls(isBusy:=False), DispatcherPriority.Background)
        End If
    End Sub

    Private Sub UpdateProcessBoundControls(isBusy As Boolean)
        If isBusy Then
            SetActionButtonsEnabled(False)
            If OpenMountFolderButton IsNot Nothing Then
                OpenMountFolderButton.IsEnabled = False
            End If
            Return
        End If

        If Not _operationInProgress Then
            SetActionButtonsEnabled(True)
            UpdateActionButtonsState()
        End If
        UpdateOpenMountFolderButtonState()
    End Sub

    ' Disable ALL action buttons and controls during operations
    Private Sub DisableAllControls()
        _operationInProgress = True
        UpdateWorkspaceFolderControlsState()

        ' Disable all action buttons
        SetActionButtonsEnabled(False)

        ' Newly enforced: Clear + Create WinPE buttons disabled during any DISM operation
        If ClearButton IsNot Nothing Then ClearButton.IsEnabled = False
        If _CreateWinPE IsNot Nothing Then _CreateWinPE.IsEnabled = False

        ' Disable mount directory controls
        DisableMountControls()

        UpdateWinPEUiState()
    End Sub

    ' Re-enable controls based on current state
    Private Sub EnableAllControls()
        _operationInProgress = False
        UpdateWorkspaceFolderControlsState()

        If WimImagesListBox IsNot Nothing Then WimImagesListBox.IsEnabled = True

        ' Re-enable Create WinPE button when not in an operation (allow even if mounted? keep disabled if mounted to avoid conflicts)
        If _CreateWinPE IsNot Nothing Then
            _CreateWinPE.IsEnabled = Not _operationInProgress AndAlso Not _isMounted
        End If

        ' Re-enable Clear button only when a WIM is selected, not mounted, and no operation in progress
        If ClearButton IsNot Nothing Then
            ClearButton.IsEnabled = Not _operationInProgress AndAlso Not _isMounted AndAlso Not String.IsNullOrEmpty(_wimPath)
        End If

        SetActionButtonsEnabled(True)
        RestoreMountButtonState()
        UpdateWinPEUiState()
    End Sub

    ' Legacy method for backward compatibility - now calls DisableAllControls
    Private Sub DisableActionButtons()
        DisableAllControls()
    End Sub

    ' Legacy method for backward compatibility - now calls EnableAllControls
    Private Sub EnableActionButtons()
        EnableAllControls()
    End Sub

    Private Async Sub MountActionButton_Click(sender As Object, e As RoutedEventArgs)
        If WimImagesListBox.SelectedItems.Count <> 1 Then
            MessageBox.Show("Select exactly one index to mount.", "DISM", MessageBoxButton.OK, MessageBoxImage.Information)
            Return
        End If

        DisableAllControls() ' ✅ Updated






        Try
            Await MountSelectedImageWithDirCheckAsync()
        Finally
            EnableAllControls() ' ✅ Updated
        End Try
    End Sub

    Private Function TryGetSelectedIndex(ByRef idx As Integer) As Boolean
        idx = -1
        If WimImagesListBox.SelectedItem Is Nothing Then Return False

        ' Handle ListBoxItem with Tag
        If TypeOf WimImagesListBox.SelectedItem Is ListBoxItem Then
            Dim item = DirectCast(WimImagesListBox.SelectedItem, ListBoxItem)
            If item.Tag IsNot Nothing AndAlso TypeOf item.Tag Is Integer Then
                idx = CInt(item.Tag)
                Return True
            End If

            ' Fallback: try to parse textual content inside the ListBoxItem
            Dim contentText = TryCast(item.Content, String)
            If Not String.IsNullOrWhiteSpace(contentText) Then
                Dim matchFromContent = SelectedIndexRegex.Match(contentText)
                If matchFromContent.Success AndAlso Integer.TryParse(matchFromContent.Groups(1).Value, idx) Then
                    Return True
                End If
            End If
        End If

        ' Fallback: parse from string (legacy compatibility)
        Dim selectedText = TryCast(WimImagesListBox.SelectedItem, String)
        If Not String.IsNullOrWhiteSpace(selectedText) Then
            Dim m = SelectedIndexRegex.Match(selectedText)
            If m.Success AndAlso Integer.TryParse(m.Groups(1).Value, idx) Then
                Return True
            End If
        End If

        ' Final fallback: derive index based on list order (1-based like DISM indexes)
        If WimImagesListBox.SelectedIndex >= 0 Then
            idx = WimImagesListBox.SelectedIndex + 1
            Return True
        End If

        Return False
    End Function

    ' HELPER: Validate that exactly one WIM index is selected
    Private Function ValidateSingleSelection(operationName As String) As Boolean
        If WimImagesListBox.SelectedItems.Count <> 1 Then
            MessageBox.Show($"Select exactly one index to {operationName}.", "DISM", MessageBoxButton.OK, MessageBoxImage.Information)
            Return False
        End If
        Return True
    End Function

    Private Async Function MountSelectedImageWithDirCheckAsync() As Task
        If Not IsAdministrator() Then
            MessageBox.Show("Administrator privileges required.", "DISM", MessageBoxButton.OK, MessageBoxImage.Warning)
            Return
        End If
        Dim mountPath As String = Nothing
        If Not EnsureMountDirectory(mountPath) Then
            Return
        End If

        ' Disable controls immediately when mount operation starts
        DisableMountControls()

        If Not IsDirectoryEmpty(mountPath) Then
            Dim prompt = "Mount directory is not empty." & Environment.NewLine &
                         "Attempt /Unmount-Image /Discard then /Cleanup-Mountpoints automatically?" & Environment.NewLine &
                         "Yes = Try discard + cleanup" & Environment.NewLine &
                         "No = Cancel"
            Dim resp = MessageBox.Show(prompt, "Mount Directory Not Empty", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            If resp = MessageBoxResult.Yes Then
                Dim unmountArguments = $"/Unmount-Image /MountDir:""{mountPath}"" /Discard"
                Await RunUnmountWithLockRecoveryAsync(mountPath, unmountArguments)
                Await RunDismSimpleAsync(" /Cleanup-Mountpoints")
                If Not IsDirectoryEmpty(mountPath) Then
                    MessageBox.Show("Directory still not empty. Aborting mount.", "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
                    UpdateMountDirState()
                    Return
                End If
            Else
                ' Re-enable controls if user cancels
                UpdateMountDirState()
                Return
            End If
        End If

        Dim idx As Integer
        If Not TryGetSelectedIndex(idx) Then
            MessageBox.Show("Could not parse selected index.", "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
            ' Re-enable controls on error
            UpdateMountDirState()
            Return
        End If

        Dim cleanup = Await RunDismSimpleAsync(" /Cleanup-Mountpoints")
        If cleanup.ExitCode <> 0 Then
            MessageBox.Show("Cleanup failed:" & Environment.NewLine & cleanup.StdErr, "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
            ' Re-enable controls on error
            UpdateMountDirState()
            Return
        End If

        If Not _imageSizes.TryGetValue(idx, _expectedMountSizeBytes) Then
            _expectedMountSizeBytes = 0
        End If
        PrepareMountProgressUi()

        ' Start real-time folder monitoring on separate thread
        _mountMonitorCts = New CancellationTokenSource()
        Dim monitorTask = MonitorMountDirAsync(mountPath, _mountMonitorCts.Token)

        Dim args = String.Format("/Mount-Image /ImageFile:""{0}"" /Index:{1} /MountDir:""{2}""", _wimPath, idx, mountPath)

        ShowMountDebugInfo(args)

        Dim result = Await RunDismSimpleAsync(args)

        ' Stop monitoring
        _mountMonitorCts.Cancel()
        Try
            Await Task.WhenAny(monitorTask, Task.Delay(MonitorCancellationTimeoutMs)) ' Wait up to 2 seconds for monitor to finish
        Catch
            ' Ignore cancellation exceptions
        End Try

        If result.ExitCode = 0 Then
            ' Show success notification in progress panel
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Text = "100%"
                MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
            End If

            _isMounted = True
            UpdateWindowTitle()
            UpdateMountUi()

            ' Wait 3 seconds to show success, then reset
            Await Task.Delay(SuccessDisplayDelayMs)

            ' Reset text color before hiding
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Foreground = New SolidColorBrush(Color.FromRgb(&HCC, &HCC, &HCC))
            End If

            ResetMountProgressUi()

            ' ✅ NEW: Load and display log file after successful mount
            Await LoadAndDisplayLogFileAsync(mountPath)
        Else
            MessageBox.Show("Mount failed (code " & result.ExitCode & "):" & Environment.NewLine & result.StdErr, "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
            ResetMountProgressUi()
        End If

        ' Update MountDir state after mount operation (re-evaluates and enables/disables based on directory)
        UpdateMountDirState()
    End Function

    Private Sub PrepareMountProgressUi()
        ResetProgressTracking()

        Dim est = If(_expectedMountSizeBytes > 0, FormatBytes(_expectedMountSizeBytes), "Unknown")
        SetProgressText("0%", $"0 / {est}")
    End Sub

    Private Sub ShowOperationSummaryStatus(header As String, detail As String)
        SetProgressText(header, detail)
    End Sub

    Private Async Sub ResetMountProgressUi()
        ' Wait 1 second before hiding
        Await Task.Delay(ProgressResetDelayMs)

        _expectedMountSizeBytes = 0

        ' Reset and hide progress text blocks
        If MountSizeProgressText IsNot Nothing Then
            MountSizeProgressText.Text = " "
        End If

        If MountSizeProgressTextDetail IsNot Nothing Then
            MountSizeProgressTextDetail.Text = ""
        End If
    End Sub


    ' Simplified: Monitor directory size changes
    Private Async Function MonitorMountDirAsync(mountDir As String, ct As CancellationToken) As Task
        While Not ct.IsCancellationRequested
            If Not Directory.Exists(mountDir) Then
                Exit While
            End If

            Try
                ' Get current directory size
                Dim currentSize = Await Task.Run(Function() GetDirectorySize(mountDir), ct)

                ' Update UI with current size
                Await Dispatcher.InvokeAsync(Sub() UpdateMountSizeProgress(currentSize))

                ' Wait before next check
                Await Task.Delay(MonitoringPollIntervalMs, ct)

            Catch ex As OperationCanceledException
                Exit While
            Catch
                ' Continue monitoring even if scan fails
            End Try
        End While
    End Function
    ' Simplified: Calculate directory size with CMD fallback
    Private Function GetDirectorySize(root As String) As Long
        If Not Directory.Exists(root) Then
            Return 0
        End If

        Dim total As Long = 0
        Dim enumerationFailed As Boolean = False

        Try
            For Each filePath In Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                Try
                    total += New FileInfo(filePath).Length
                Catch
                    ' Skip inaccessible files
                End Try
            Next
        Catch
            ' If enumeration fails completely, mark for CMD fallback
            enumerationFailed = True
        End Try

        ' Use CMD fallback if enumeration failed OR returned zero (likely inaccessible directory)
        If enumerationFailed OrElse total = 0 Then
            Dim cmdSize = GetDirectorySizeViaCmdLine(root)
            If cmdSize > 0 Then
                Debug.WriteLine($"CMD fallback succeeded: {FormatBytes(cmdSize)} for {root}")
                Return cmdSize
            End If
        End If

        Return total
    End Function
    ' CMD fallback: Use DIR command to calculate directory size
    Private Function GetDirectorySizeViaCmdLine(root As String) As Long
        If Not Directory.Exists(root) Then
            Return 0
        End If

        Try
            ' Build CMD command: dir /s "path" | find "File(s)"
            Dim psi As New ProcessStartInfo With {
            .FileName = "cmd.exe",
            .Arguments = $"/c ""for /f ""usebackq tokens=3"" %a in (`dir /s ""{root}"" ^| find ""File(s)""`) do @echo %a""",
            .UseShellExecute = False,
            .RedirectStandardOutput = True,
            .RedirectStandardError = True,
            .CreateNoWindow = True
        }

            Using p As Process = Process.Start(psi)
                Dim output = p.StandardOutput.ReadToEnd()
                p.WaitForExit()

                If p.ExitCode = 0 AndAlso Not String.IsNullOrWhiteSpace(output) Then
                    ' Parse last line (last "Total size: X bytes")
                    Dim lines = output.Split({ControlChars.Cr, ControlChars.Lf}, StringSplitOptions.RemoveEmptyEntries)

                    If lines.Length > 0 Then
                        ' Get last valid size value (remove commas)
                        Dim lastLine = lines(lines.Length - 1).Trim().Replace(",", "")

                        Dim sizeValue As Long
                        If Long.TryParse(lastLine, sizeValue) Then
                            Return sizeValue
                        End If
                    End If
                End If
            End Using
        Catch ex As Exception
            ' Silent fail - return 0
            Debug.WriteLine($"CMD fallback failed: {ex.Message}")
        End Try

        Return 0
    End Function

    ' OPTIMIZED: Update progress UI with debouncing
    Private Sub UpdateMountSizeProgress(bytesCopied As Long)
        ' No need for CheckAccess - caller ensures we're on UI thread
        If MountSizeProgressText Is Nothing OrElse MountSizeProgressTextDetail Is Nothing Then
            Return
        End If

        If _expectedMountSizeBytes <= 0 Then
            ' Only update if changed significantly (>1MB difference)
            If Math.Abs(bytesCopied - _lastReportedBytes) > ProgressUpdateThresholdBytes Then
                MountSizeProgressTextDetail.Text = $"{FormatBytes(bytesCopied)} / Unknown"
                _lastReportedBytes = bytesCopied
            End If
            Return
        End If

        Dim pct = CInt(Math.Min(100.0, (bytesCopied * 100.0) / _expectedMountSizeBytes))

        ' Debounce: Only update if percentage changed or bytes changed significantly
        If pct <> _lastReportedPercentage OrElse
           Math.Abs(bytesCopied - _lastReportedBytes) > (_expectedMountSizeBytes \ 100) Then

            MountSizeProgressText.Text = $"{pct}%"
            MountSizeProgressTextDetail.Text = $"{FormatBytes(bytesCopied)} / {FormatBytes(_expectedMountSizeBytes)}"

            _lastReportedPercentage = pct
            _lastReportedBytes = bytesCopied
        End If
    End Sub

    Private Function FormatBytes(value As Long) As String
        Dim units = {"B", "KB", "MB", "GB", "TB"}
        Dim dbl = CDbl(value)
        Dim idx = 0
        While dbl >= 1024 AndAlso idx < units.Length - 1
            dbl /= 1024
            idx += 1
        End While
        Return $"{dbl:0.##} {units(idx)}"
    End Function

    Private Function GetBootVolumeLabelForCurrentBuild() As String
        Dim arch = _labPeManifest?.Architecture
        If String.IsNullOrWhiteSpace(arch) Then
            Return WinPeBootVolumeLabel
        End If

        Select Case arch.Trim().ToLowerInvariant()
            Case "x64", "amd64"
                Return "WinPE_AMD64"
            Case "arm64"
                Return "WinPE_ARM64"
            Case Else
                Return WinPeBootVolumeLabel
        End Select
    End Function

    Private Function CalculateBootPartitionSizeBytes(totalBytes As Long) As Long
        Dim cappedDefault = Math.Min(DefaultBootPartitionBytes, MaxFat32PartitionBytes)
        Dim bootBytes = cappedDefault
        If totalBytes - bootBytes < MinDataPartitionBytes Then
            bootBytes = Math.Max(MinBootPartitionBytes, totalBytes - MinDataPartitionBytes)
        End If
        If bootBytes > MaxFat32PartitionBytes Then
            bootBytes = MaxFat32PartitionBytes
        End If
        If bootBytes <= 0 OrElse totalBytes - bootBytes <= 0 Then
            Return 0
        End If
        Return bootBytes
    End Function

    Private Function IsDriveLetterAvailable(letter As Char) As Boolean
        Dim upper = Char.ToUpperInvariant(letter)
        Return Not DriveInfo.GetDrives().Any(Function(di) Char.ToUpperInvariant(di.Name(0)) = upper)
    End Function

    Private Function EnsureWinPeDriveLettersAvailable() As Boolean
        Dim conflicts As New List(Of Char)()
        If Not IsDriveLetterAvailable(WinPeBootDriveLetter) Then
            conflicts.Add(WinPeBootDriveLetter)
        End If
        If Not IsDriveLetterAvailable(WinPeDataDriveLetter) Then
            conflicts.Add(WinPeDataDriveLetter)
        End If

        If conflicts.Count = 0 Then
            Return True
        End If

        Dim letters = String.Join(", ", conflicts.Select(Function(c) $"{Char.ToUpperInvariant(c)}:"))
        MessageBox.Show($"Drive letter(s) {letters} are currently in use. Please free them before preparing WinPE media.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Warning)
        Return False
    End Function

    Private Function TruncatePathForStatus(path As String, maxLength As Integer) As String
        If String.IsNullOrEmpty(path) OrElse path.Length <= maxLength Then
            Return path
        End If
        Dim suffixLength = Math.Max(1, maxLength - 3)
        Return "..." & path.Substring(path.Length - suffixLength)
    End Function

    Private Async Function UnmountImageAsync() As Task
        If Not _isMounted Then
            MessageBox.Show("No image is currently mounted.", "DISM", MessageBoxButton.OK, MessageBoxImage.Information)
            Return
        End If
        Dim mountPath As String = Nothing
        If Not EnsureMountDirectory(mountPath) Then
            Return
        End If

        Dim prompt = "Do you want to save changes before unmounting this image?"
        Dim choice = MessageBox.Show(prompt, "Save changes to image", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes)
        If choice = MessageBoxResult.Cancel Then Return

        ' Get initial size before unmount
        Dim initialSize As Long = 0
        Try
            initialSize = Await Task.Run(Function() GetDirectorySize(mountPath))
        Catch
            ' Continue even if we can't get initial size
        End Try

        _expectedMountSizeBytes = initialSize
        PrepareUnmountProgressUi(initialSize)

        Dim commitSwitch As String = If(choice = MessageBoxResult.Yes, "/Commit", "/Discard")
        Dim unmountArgs = $"/Unmount-Image /MountDir:""" & mountPath & """ " & commitSwitch

        ' Start real-time folder monitoring on separate thread (countdown to zero)
        _mountMonitorCts = New CancellationTokenSource()
        Dim monitorTask = MonitorUnmountDirAsync(mountPath, _mountMonitorCts.Token)

        Dim result = Await RunUnmountWithLockRecoveryAsync(mountPath, unmountArgs)

        ' Stop monitoring
        _mountMonitorCts.Cancel()
        Try
            Await Task.WhenAny(monitorTask, Task.Delay(MonitorCancellationTimeoutMs)) ' Wait up to 2 seconds for monitor to finish
        Catch
            ' Ignore cancellation exceptions
        End Try

        If result.ExitCode = 0 Then
            _isMounted = False
            UpdateWindowTitle()
            UpdateMountUi()

            ' ✅ NEW: Hide log readout after successful unmount
            HideLogReadOut()

            ' Show success notification in progress panel
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Text = "100%"
                MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
            End If

            ' Wait 3 seconds to show success, then reset
            Await Task.Delay(SuccessDisplayDelayMs)

            ' Reset text color before hiding
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Foreground = New SolidColorBrush(Color.FromRgb(&HCC, &HCC, &HCC))
            End If

            ResetMountProgressUi()

            Await RunDismSimpleAsync(" /Cleanup-Mountpoints")
        End If

        ResetMountProgressUi()

        ' Update MountDir state after unmount operation
        UpdateMountDirState()
    End Function

    ' Prepare UI for unmount progress (countdown)
    Private Sub PrepareUnmountProgressUi(initialSize As Long)
        ResetProgressTracking()

        Dim sizeStr = If(initialSize > 0, FormatBytes(initialSize), "Unknown")
        SetProgressText("0%", $"{sizeStr} / {sizeStr}")
    End Sub

    ' Minimal unmount monitoring (fixed interval, no adaptive/stall logic)
    Private Async Function MonitorUnmountDirAsync(mountDir As String, ct As CancellationToken) As Task
        Dim baselineSet As Boolean = False

        While Not ct.IsCancellationRequested
            Dim currentSize As Long = 0
            If Directory.Exists(mountDir) Then
                Try
                    currentSize = Await Task.Run(Function() GetDirectorySize(mountDir), ct)
                Catch ex As OperationCanceledException
                    Exit While
                Catch
                    ' Ignore errors, treat as partial size
                End Try
            End If

            ' Establish baseline once if missing
            If Not baselineSet AndAlso _expectedMountSizeBytes <= 0 AndAlso currentSize > 0 Then
                _expectedMountSizeBytes = currentSize
                baselineSet = True
                Await Dispatcher.InvokeAsync(Sub()
                                                 If MountSizeProgressText IsNot Nothing Then
                                                     MountSizeProgressText.Text = "0%"
                                                 End If
                                                 If MountSizeProgressTextDetail IsNot Nothing Then
                                                     Dim sizeStr = FormatBytes(currentSize)
                                                     MountSizeProgressTextDetail.Text = $"{sizeStr} / {sizeStr}"
                                                 End If
                                             End Sub, DispatcherPriority.Background)
            End If

            Await Dispatcher.InvokeAsync(Sub() UpdateUnmountSizeProgress(currentSize), DispatcherPriority.Background)

            Try
                Await Task.Delay(MonitoringPollIntervalMs, ct) ' Fixed 500ms poll
            Catch ex As OperationCanceledException
                Exit While
            End Try
        End While

        ' Final update after cancellation or completion
        Dim finalSize As Long = 0
        If Directory.Exists(mountDir) Then
            Try
                finalSize = Await Task.Run(Function() GetDirectorySize(mountDir))
            Catch
                finalSize = 0
            End Try
        End If
        Await Dispatcher.InvokeAsync(Sub() UpdateUnmountSizeProgress(finalSize), DispatcherPriority.Background)
    End Function

    ' OPTIMIZED: Update unmount progress UI (countdown from initial to zero)
    Private Sub UpdateUnmountSizeProgress(currentBytes As Long)
        ' No need for CheckAccess - caller ensures we're on UI thread
        If MountSizeProgressText Is Nothing OrElse MountSizeProgressTextDetail Is Nothing Then
            Return
        End If

        ' If we don't have an initial size snapshot, we cannot show accurate progress
        ' This should never happen if PrepareUnmountProgressUi was called correctly
        If _expectedMountSizeBytes <= 0 Then
            ' Fallback: Use current size as baseline if we somehow missed the initial snapshot
            ' This ensures we always have SOME reference point
            If currentBytes > 0 AndAlso _expectedMountSizeBytes = 0 Then
                _expectedMountSizeBytes = currentBytes
                ' Update UI to show initial state
                If MountSizeProgressText IsNot Nothing Then
                    MountSizeProgressText.Text = "Processing..."
                End If
                If MountSizeProgressTextDetail IsNot Nothing Then
                    Dim sizeStr = FormatBytes(currentBytes)
                    MountSizeProgressTextDetail.Text = $"{sizeStr} remaining"
                End If
                _lastReportedBytes = currentBytes
                _lastReportedPercentage = 0
            Else
                ' Really can't determine progress - show processing status with current size
                ' This may happen if unmount completes quickly or if monitoring is too slow
                If Math.Abs(currentBytes - _lastReportedBytes) > ProgressUpdateThresholdBytes Then ' Update every 1MB change
                    MountSizeProgressText.Text = "Processing..."
                    MountSizeProgressTextDetail.Text = If(currentBytes > 0,
                        $"{FormatBytes(currentBytes)} remaining",
                        "Finalizing...")
                    _lastReportedBytes = currentBytes
                End If
            End If
            Return
        End If

        ' Calculate accurate percentage based on initial snapshot
        ' Percentage represents how much has been REMOVED (0% = nothing removed, 100% = everything removed)
        Dim bytesRemoved = _expectedMountSizeBytes - currentBytes
        Dim pct = CInt(Math.Min(100.0, Math.Max(0.0, (bytesRemoved * 100.0) / _expectedMountSizeBytes)))

        ' Debounce updates - only update if percentage changed OR significant byte change
        If pct <> _lastReportedPercentage OrElse
           Math.Abs(currentBytes - _lastReportedBytes) > (_expectedMountSizeBytes \ 100) Then

            ' Update percentage display with a percent suffix for clarity
            MountSizeProgressText.Text = $"{pct}%"

            ' Update detailed progress: "Current Size / Initial Snapshot Size"
            ' This shows: remaining bytes / original bytes (e.g., "1.2 GB / 3.5 GB")
            MountSizeProgressTextDetail.Text = $"{FormatBytes(currentBytes)} / {FormatBytes(_expectedMountSizeBytes)}"

            ' Store last reported values for debouncing
            _lastReportedPercentage = pct
            _lastReportedBytes = currentBytes
        End If
    End Sub

    Private Function IsDirectoryEmpty(path As String) As Boolean
        If String.IsNullOrWhiteSpace(path) OrElse Not Directory.Exists(path) Then Return True
        Try
            Return Not Directory.EnumerateFileSystemEntries(path).Any()
        Catch
            Return True
        End Try
    End Function

    Private Async Sub UnmountActionButton_Click(sender As Object, e As RoutedEventArgs)
        ' Disable all action buttons immediately
        DisableActionButtons()

        Try
            Await UnmountImageAsync()
        Finally
            ' Re-enable buttons after operation completes
            EnableActionButtons()
            UpdateActionButtonsState()
        End Try
    End Sub

    Private Sub UpdateMountUi()
        UpdateActionButtonsState()
        UpdateMountDirState()
        UpdateOpenMountFolderButtonState() ' ✅ This updates the Open Mount Folder button
        UpdateWindowTitle()
    End Sub

    Private Sub EnsureDefaultWimSelection()
        If _isMounted OrElse _operationInProgress Then
            Return
        End If

        If String.IsNullOrEmpty(_wimPath) Then
            Return
        End If

        If WimImagesListBox Is Nothing OrElse WimImagesListBox.Items.Count = 0 Then
            Return
        End If

        If WimImagesListBox.SelectedItems.Count > 0 Then
            Return
        End If

        Dim mountPath = GetConfiguredMountDirectory()
        Dim mountDirReady = String.IsNullOrWhiteSpace(mountPath) OrElse Not Directory.Exists(mountPath) OrElse IsDirectoryEmpty(mountPath)

        If mountDirReady Then
            WimImagesListBox.SelectedIndex = 0
        End If
    End Sub

    Private Sub RestoreMountButtonState()
        EnsureDefaultWimSelection()
        UpdateMountUi()
    End Sub

    Private Sub UpdateWindowTitle()
        Dim card = TryCast(FindName("CurrentImageCard"), Border)
        Dim fileNameText = TryCast(FindName("CurrentImageFileNameText"), TextBlock)
        Dim indexText = TryCast(FindName("CurrentImageIndexText"), TextBlock)
        Dim nameText = TryCast(FindName("CurrentImageNameText"), TextBlock)
        Dim editionText = TryCast(FindName("CurrentImageEditionText"), TextBlock)
        Dim architectureText = TryCast(FindName("CurrentImageArchitectureText"), TextBlock)
        Dim buildText = TryCast(FindName("CurrentImageBuildText"), TextBlock)
        Dim sizeText = TryCast(FindName("CurrentImageSizeText"), TextBlock)
        Dim mountBadge = TryCast(FindName("CurrentImageMountBadge"), Border)
        Dim mountStatusText = TryCast(FindName("CurrentImageMountStatusText"), TextBlock)
        Dim mountPathText = TryCast(FindName("CurrentImageMountPathText"), TextBlock)

        If card Is Nothing OrElse fileNameText Is Nothing OrElse indexText Is Nothing OrElse
           nameText Is Nothing OrElse editionText Is Nothing OrElse architectureText Is Nothing OrElse
           buildText Is Nothing OrElse sizeText Is Nothing OrElse mountBadge Is Nothing OrElse
           mountStatusText Is Nothing OrElse mountPathText Is Nothing Then
            Return
        End If

        Dim selectedItem = TryCast(WimImagesListBox?.SelectedItem, ListBoxItem)
        Dim selectedIndex As Integer
        If String.IsNullOrWhiteSpace(_wimPath) OrElse
           selectedItem Is Nothing OrElse
           Not Integer.TryParse(Convert.ToString(selectedItem.Tag), selectedIndex) OrElse
           Not _wimImageMetadata.ContainsKey(selectedIndex) Then
            card.Visibility = Visibility.Collapsed
            Return
        End If

        Dim metadata = _wimImageMetadata(selectedIndex)
        Dim fileName = Path.GetFileName(_wimPath)
        fileNameText.Text = fileName
        fileNameText.ToolTip = _wimPath
        indexText.Text = metadata.Index.ToString()
        nameText.Text = DisplayMetadataValue(metadata.Name)
        nameText.ToolTip = metadata.Name
        editionText.Text = DisplayMetadataValue(metadata.Edition)
        editionText.ToolTip = metadata.Edition
        architectureText.Text = DisplayMetadataValue(metadata.Architecture)
        buildText.Text = DisplayMetadataValue(metadata.Build)
        sizeText.Text = If(metadata.SizeBytes.HasValue, FormatBytes(metadata.SizeBytes.Value), "—")

        Dim mountPath = GetConfiguredMountDirectory()
        mountPathText.Text = mountPath
        mountPathText.ToolTip = mountPath

        If _isMounted Then
            mountStatusText.Text = "MOUNTED"
            mountStatusText.Foreground = New SolidColorBrush(Color.FromRgb(&H70, &HE0, &HA0))
            mountBadge.BorderBrush = New SolidColorBrush(Color.FromRgb(&H35, &HB9, &H78))
            mountBadge.Background = New SolidColorBrush(Color.FromArgb(&H30, &H35, &HB9, &H78))
        Else
            mountStatusText.Text = "SELECTED"
            mountStatusText.Foreground = New SolidColorBrush(Color.FromRgb(&HFF, &HD5, &H4F))
            mountBadge.BorderBrush = New SolidColorBrush(Color.FromRgb(&HFF, &HC1, &H7))
            mountBadge.Background = New SolidColorBrush(Color.FromArgb(&H28, &HFF, &HC1, &H7))
        End If

        card.Visibility = Visibility.Visible
    End Sub

    Private Shared Function DisplayMetadataValue(value As String) As String
        Return If(String.IsNullOrWhiteSpace(value), "—", value)
    End Function

    ' This should be called in UpdateActionButtonsState
    Private Sub UpdateOpenMountFolderButtonState()
        If OpenMountFolderButton IsNot Nothing Then
            ' Show button when mounted and directory is not empty
            Dim mountPath = GetConfiguredMountDirectory()
            Dim shouldShow = _isMounted AndAlso
                     Not String.IsNullOrWhiteSpace(mountPath) AndAlso
                     Directory.Exists(mountPath) AndAlso
                     Not IsDirectoryEmpty(mountPath)

            OpenMountFolderButton.Visibility = If(shouldShow, Visibility.Visible, Visibility.Collapsed)
            OpenMountFolderButton.IsEnabled = shouldShow ' ✅ If visible, it's always enabled
        End If
    End Sub

    Private Async Function RunDismSimpleAsync(arguments As String) As Task(Of (ExitCode As Integer, StdOut As String, StdErr As String))
        Await _dismOpLock.WaitAsync()
        EnterProcessBusyState()
        Try
            Dim psi As New ProcessStartInfo("dism.exe", arguments) With {
                .UseShellExecute = False,
                .RedirectStandardOutput = True,
                .RedirectStandardError = True,
                .CreateNoWindow = True
            }
            StartDismIndicator()
            Using p As Process = Process.Start(psi)
                If p Is Nothing Then
                    Throw New InvalidOperationException("Failed to start dism.exe.")
                End If

                Dim measurement = DismProcessPolicy.Apply(p, arguments)
                Dim stdOutTask = p.StandardOutput.ReadToEndAsync()
                Dim stdErrTask = p.StandardError.ReadToEndAsync()
                Await p.WaitForExitAsync()
                Dim result = (p.ExitCode, Await stdOutTask, Await stdErrTask)
                measurement.Complete(p.ExitCode)
                Return result
            End Using
        Catch ex As Exception
            Return (-1, "", "Exception: " & ex.Message)
        Finally
            StopDismIndicator()
            ExitProcessBusyState()
            _dismOpLock.Release()
        End Try
    End Function

    Private Async Function RunUnmountWithLockRecoveryAsync(mountPath As String, unmountArguments As String) As Task(Of (ExitCode As Integer, StdOut As String, StdErr As String))
        Dim result = Await RunDismSimpleAsync(unmountArguments)
        If result.ExitCode = 0 Then
            Return result
        End If

        Await RunDismSimpleAsync("/Cleanup-Mountpoints")
        If Not Directory.Exists(mountPath) OrElse IsDirectoryEmpty(mountPath) Then
            Return (0, result.StdOut, result.StdErr)
        End If

        result = Await RunDismSimpleAsync(unmountArguments)
        If result.ExitCode = 0 Then
            Return result
        End If

        Dim releasedLocks = Await TryReleaseMountLockingProcessesAsync(mountPath)
        If Not releasedLocks Then
            Return result
        End If

        Return Await RunDismSimpleAsync(unmountArguments)
    End Function

    Private Async Function TryReleaseMountLockingProcessesAsync(mountPath As String) As Task(Of Boolean)
        UpdateWinPEStatus("Checking for processes using the mount folder...", mountPath, displayAsCreation:=False)
        Dim lockingProcesses = Await Task.Run(Function() FindMountLockingProcesses(mountPath))
        If lockingProcesses.Count = 0 Then
            Return False
        End If

        Dim eligible As New List(Of MountLockingProcess)()
        Dim skippedCount As Integer = 0
        For Each lockingProcess In lockingProcesses.GroupBy(Function(item) item.ProcessId).Select(Function(group) group.First())
            If CanTerminateMountLockingProcess(lockingProcess) Then
                eligible.Add(lockingProcess)
            Else
                skippedCount += 1
            End If
        Next

        If eligible.Count = 0 Then
            MessageBox.Show("Windows identified processes using the mount, but they are system services, protected processes, or are no longer running. DISM Lab will not terminate them.",
                            "Mount Folder In Use", MessageBoxButton.OK, MessageBoxImage.Warning)
            Return False
        End If

        Dim processLines = eligible.Take(12).Select(Function(item) $"{item.ProcessName} (PID {item.ProcessId})").ToList()
        If eligible.Count > processLines.Count Then
            processLines.Add($"...and {eligible.Count - processLines.Count} more")
        End If

        Dim skippedText = If(skippedCount > 0, $"{Environment.NewLine}{skippedCount} protected or service process(es) will not be stopped.", String.Empty)
        Dim prompt = $"The following processes are preventing DISM from releasing:{Environment.NewLine}{mountPath}{Environment.NewLine}{Environment.NewLine}" &
                     String.Join(Environment.NewLine, processLines) &
                     $"{Environment.NewLine}{Environment.NewLine}Stop these processes and retry the unmount? Unsaved work in them may be lost.{skippedText}"
        If MessageBox.Show(prompt, "Recover Stuck DISM Mount", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) <> MessageBoxResult.Yes Then
            Return False
        End If

        Dim stoppedCount As Integer = 0
        Dim failures As New List(Of String)()
        For Each lockingProcess In eligible
            Try
                Using lockingProcessInstance As Process = Diagnostics.Process.GetProcessById(lockingProcess.ProcessId)
                    If lockingProcessInstance.StartTime.ToUniversalTime().ToFileTimeUtc() <> lockingProcess.StartTimeFileTime Then
                        Continue For
                    End If

                    lockingProcessInstance.Kill()
                    Dim exitedTask = lockingProcessInstance.WaitForExitAsync()
                    Await Task.WhenAny(exitedTask, Task.Delay(3000))
                    If lockingProcessInstance.HasExited Then
                        stoppedCount += 1
                    Else
                        failures.Add($"{lockingProcess.ProcessName} (PID {lockingProcess.ProcessId}) did not exit")
                    End If
                End Using
            Catch ex As ArgumentException
                stoppedCount += 1
            Catch ex As Exception
                failures.Add($"{lockingProcess.ProcessName} (PID {lockingProcess.ProcessId}): {ex.Message}")
            End Try
        Next

        If failures.Count > 0 Then
            MessageBox.Show("Some locking processes could not be stopped:" & Environment.NewLine & Environment.NewLine & String.Join(Environment.NewLine, failures),
                            "Mount Recovery", MessageBoxButton.OK, MessageBoxImage.Warning)
        End If

        Return stoppedCount > 0
    End Function

    Private Shared Function CanTerminateMountLockingProcess(lockingProcess As MountLockingProcess) As Boolean
        If lockingProcess Is Nothing OrElse lockingProcess.IsServiceOrCritical OrElse lockingProcess.ProcessId <= 4 OrElse lockingProcess.ProcessId = Environment.ProcessId Then
            Return False
        End If
        If ProtectedMountLockProcessNames.Contains(lockingProcess.ProcessName) Then
            Return False
        End If

        Try
            Using lockingProcessInstance As Process = Diagnostics.Process.GetProcessById(lockingProcess.ProcessId)
                Return lockingProcessInstance.StartTime.ToUniversalTime().ToFileTimeUtc() = lockingProcess.StartTimeFileTime
            End Using
        Catch
            Return False
        End Try
    End Function

    Private Shared Function FindMountLockingProcesses(mountPath As String) As List(Of MountLockingProcess)
        Dim lockedResources = FindSharingLockedResources(mountPath)
        If lockedResources.Count = 0 Then
            Return New List(Of MountLockingProcess)()
        End If

        Dim sessionHandle As UInteger
        Dim sessionKey As New StringBuilder(32)
        If RmStartSession(sessionHandle, 0, sessionKey) <> 0 Then
            Return New List(Of MountLockingProcess)()
        End If

        Try
            Dim registeredAny As Boolean = False
            Dim lockedFiles = lockedResources.Where(Function(path) File.Exists(path)).ToArray()
            If lockedFiles.Length > 0 Then
                registeredAny = RmRegisterResources(sessionHandle, CUInt(lockedFiles.Length), lockedFiles, 0, IntPtr.Zero, 0, IntPtr.Zero) = 0
            End If

            Dim lockedDirectories = lockedResources.Where(Function(path) Directory.Exists(path)).ToArray()
            If lockedDirectories.Length > 0 Then
                registeredAny = (RmRegisterResources(sessionHandle, CUInt(lockedDirectories.Length), lockedDirectories, 0, IntPtr.Zero, 0, IntPtr.Zero) = 0) OrElse registeredAny
            End If
            If Not registeredAny Then
                Return New List(Of MountLockingProcess)()
            End If

            Dim processCountNeeded As UInteger
            Dim processCount As UInteger
            Dim rebootReasons As UInteger
            Dim queryResult = RmGetListCount(sessionHandle, processCountNeeded, processCount, IntPtr.Zero, rebootReasons)
            If queryResult = 0 AndAlso processCountNeeded = 0 Then
                Return New List(Of MountLockingProcess)()
            End If
            If queryResult <> ErrorMoreData OrElse processCountNeeded = 0 Then
                Return New List(Of MountLockingProcess)()
            End If

            Dim processInfo(CInt(processCountNeeded) - 1) As RestartManagerProcessInfo
            processCount = processCountNeeded
            queryResult = RmGetList(sessionHandle, processCountNeeded, processCount, processInfo, rebootReasons)
            If queryResult <> 0 Then
                Return New List(Of MountLockingProcess)()
            End If

            Dim processes As New List(Of MountLockingProcess)()
            For index = 0 To CInt(processCount) - 1
                Dim info = processInfo(index)
                Dim processId = CInt(info.Process.ProcessId)
                Dim processName = info.ApplicationName
                Try
                    Using lockingProcessInstance As Process = Diagnostics.Process.GetProcessById(processId)
                        processName = lockingProcessInstance.ProcessName
                    End Using
                Catch
                End Try

                Dim startTime = (CLng(info.Process.StartTime.HighDateTime) << 32) Or CLng(info.Process.StartTime.LowDateTime)
                processes.Add(New MountLockingProcess With {
                    .ProcessId = processId,
                    .ProcessName = If(String.IsNullOrWhiteSpace(processName), "Unknown", processName),
                    .ApplicationName = info.ApplicationName,
                    .StartTimeFileTime = startTime,
                    .IsServiceOrCritical = info.ApplicationType = RestartManagerApplicationType.Service OrElse info.ApplicationType = RestartManagerApplicationType.Critical OrElse Not String.IsNullOrWhiteSpace(info.ServiceShortName)
                })
            Next
            Return processes
        Finally
            RmEndSession(sessionHandle)
        End Try
    End Function

    Private Shared Function FindSharingLockedResources(mountPath As String) As List(Of String)
        Dim lockedResources As New List(Of String)()
        If String.IsNullOrWhiteSpace(mountPath) OrElse Not Directory.Exists(mountPath) Then
            Return lockedResources
        End If

        Dim resources As IEnumerable(Of String)
        Try
            Dim options As New System.IO.EnumerationOptions With {
                .IgnoreInaccessible = True,
                .RecurseSubdirectories = True,
                .AttributesToSkip = FileAttributes.ReparsePoint
            }
            resources = {mountPath}.Concat(Directory.EnumerateFileSystemEntries(mountPath, "*", options))
            For Each resource In resources
                If IsSharingLocked(resource) Then
                    lockedResources.Add(resource)
                End If
            Next
        Catch ex As Exception
            Debug.WriteLine("Unable to enumerate mount resources: " & ex.Message)
        End Try
        Return lockedResources
    End Function

    Private Shared Function IsSharingLocked(path As String) As Boolean
        Using handle = CreateFile(path,
                                  DeleteAccess,
                                  FileShareRead Or FileShareWrite Or FileShareDelete,
                                  IntPtr.Zero,
                                  OpenExisting,
                                  FileFlagBackupSemantics,
                                  IntPtr.Zero)
            If Not handle.IsInvalid Then
                Return False
            End If
            Dim errorCode = Marshal.GetLastWin32Error()
            Return errorCode = ErrorSharingViolation OrElse errorCode = ErrorLockViolation
        End Using
    End Function

    Private Async Function RunCommandAsync(fileName As String, arguments As String, Optional workingDirectory As String = Nothing) As Task(Of (ExitCode As Integer, StdOut As String, StdErr As String))
        EnterProcessBusyState()
        Try
            Dim psi As New ProcessStartInfo With {
                .FileName = fileName,
                .Arguments = arguments,
                .UseShellExecute = False,
                .RedirectStandardOutput = True,
                .RedirectStandardError = True,
                .CreateNoWindow = True
            }

            If Not String.IsNullOrWhiteSpace(workingDirectory) AndAlso Directory.Exists(workingDirectory) Then
                psi.WorkingDirectory = workingDirectory
            End If

            Using proc As Process = Process.Start(psi)
                If proc Is Nothing Then
                    Return (-1, String.Empty, $"Failed to start process '{fileName}'.")
                End If

                Dim stdOutTask = proc.StandardOutput.ReadToEndAsync()
                Dim stdErrTask = proc.StandardError.ReadToEndAsync()
                Await proc.WaitForExitAsync()
                Return (proc.ExitCode, Await stdOutTask, Await stdErrTask)
            End Using
        Catch ex As Exception
            Return (-1, String.Empty, ex.Message)
        Finally
            ExitProcessBusyState()
        End Try
    End Function

    Private Shared Function MapToCopypeArchitecture(architecture As String) As String
        If String.IsNullOrWhiteSpace(architecture) Then
            Return Nothing
        End If

        Select Case architecture.Trim().ToLowerInvariant()
            Case "x64", "amd64"
                Return "amd64"
            Case "arm64"
                Return "arm64"
            Case Else
                Return Nothing
        End Select
    End Function

    Private Function LocateCopypeScript() As String
        Dim candidates As New List(Of String)()
        Dim programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        If Not String.IsNullOrEmpty(programFilesX86) Then
            Dim kitPath = Path.Combine(programFilesX86, "Windows Kits")
            If Directory.Exists(kitPath) Then
                candidates.Add(kitPath)
            End If
        End If

        Dim programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        If Not String.IsNullOrEmpty(programFiles) Then
            Dim kitPath = Path.Combine(programFiles, "Windows Kits")
            If Directory.Exists(kitPath) Then
                candidates.Add(kitPath)
            End If
        End If

        Dim matches As New List(Of String)()
        For Each root In candidates.Distinct(StringComparer.OrdinalIgnoreCase)
            Try
                Dim expectedPath = Path.Combine(root, "10", "Assessment and Deployment Kit", "Windows Preinstallation Environment", "copype.cmd")
                If File.Exists(expectedPath) Then matches.Add(expectedPath)
                matches.AddRange(Directory.EnumerateFiles(root, "copype.cmd", SearchOption.AllDirectories))
            Catch ex As Exception
                Debug.WriteLine("copype search failed: " & ex.Message)
            End Try
        Next

        Return matches.Distinct(StringComparer.OrdinalIgnoreCase).
            Where(Function(path) IsCopypeArchitectureAvailable(path, "amd64") OrElse IsCopypeArchitectureAvailable(path, "arm64")).
            OrderByDescending(Function(path) File.GetLastWriteTimeUtc(path)).FirstOrDefault()
    End Function

    Private Function LocateDandISetEnv(copypeScriptPath As String) As String
        If String.IsNullOrWhiteSpace(copypeScriptPath) Then
            Return Nothing
        End If

        Try
            Dim copypeDir = Path.GetDirectoryName(copypeScriptPath)
            If String.IsNullOrEmpty(copypeDir) Then
                Return Nothing
            End If

            Dim adkRoot = Path.GetDirectoryName(copypeDir)
            If String.IsNullOrEmpty(adkRoot) Then
                Return Nothing
            End If

            Dim dandISetEnvPath = Path.Combine(adkRoot, "Deployment Tools", "DandISetEnv.bat")
            If File.Exists(dandISetEnvPath) Then
                Return dandISetEnvPath
            End If
        Catch
        End Try

        Return Nothing
    End Function

    Private Async Function ResetWinPeRootAsync() As Task(Of Boolean)
        If Directory.Exists(WinPeRootDirectory) AndAlso Not Await DeleteDirectoryRobustAsync(WinPeRootDirectory) Then Return False

        Try
            Directory.CreateDirectory(AppStorageRoot)
            Dim winPeParent = Path.GetDirectoryName(WinPeRootDirectory)
            If Not String.IsNullOrEmpty(winPeParent) Then Directory.CreateDirectory(winPeParent)
            Return Not Directory.Exists(WinPeRootDirectory)
        Catch ex As Exception
            Debug.WriteLine("Failed to reset WinPE workspace: " & ex.Message)
            Return False
        End Try
    End Function

    Private Function NormalizeWinPeOptionalComponents(components As IEnumerable(Of String)) As List(Of String)
        Dim requested = New HashSet(Of String)(components.Where(Function(name) Not String.IsNullOrWhiteSpace(name)).Select(Function(name) name.Trim()), StringComparer.OrdinalIgnoreCase)
        If requested.Contains("WinPE-DismCmdlets") Then requested.Add("WinPE-PowerShell")
        If requested.Contains("WinPE-PowerShell") Then
            requested.Add("WinPE-WMI")
            requested.Add("WinPE-NetFX")
            requested.Add("WinPE-Scripting")
        End If
        If requested.Contains("WinPE-StorageWMI") OrElse requested.Contains("WinPE-SecureStartup") Then requested.Add("WinPE-WMI")

        Dim dependencyOrder = {"WinPE-WMI", "WinPE-NetFX", "WinPE-Scripting", "WinPE-PowerShell", "WinPE-DismCmdlets"}
        Dim ordered As New List(Of String)()
        For Each component In dependencyOrder
            If requested.Remove(component) Then ordered.Add(component)
        Next
        ordered.AddRange(requested.OrderBy(Function(name) name, StringComparer.OrdinalIgnoreCase))
        Return ordered
    End Function

    Private Function ValidateWinPeBuildInputs(copypePath As String, archToken As String, optionalComponents As IEnumerable(Of String)) As String
        If String.IsNullOrWhiteSpace(copypePath) OrElse Not File.Exists(copypePath) Then Return "copype.cmd could not be found. Install or repair the Windows ADK WinPE Add-on."
        If Not IsCopypeArchitectureAvailable(copypePath, archToken) Then Return $"The installed WinPE Add-on does not contain the {archToken} architecture."
        If ContainsWhitespace(WinPeRootDirectory) Then Return $"The WinPE workspace path cannot contain spaces: {WinPeRootDirectory}"

        Try
            Dim root = Path.GetPathRoot(Path.GetFullPath(WinPeRootDirectory))
            Dim drive = New DriveInfo(root)
            If drive.AvailableFreeSpace < MinWinPeWorkspaceFreeBytes Then
                Return $"At least {FormatBytes(MinWinPeWorkspaceFreeBytes)} of free space is required on {root}. Available: {FormatBytes(drive.AvailableFreeSpace)}."
            End If
        Catch ex As Exception
            Return "The WinPE workspace drive could not be validated: " & ex.Message
        End Try

        If optionalComponents.Any() Then
            Dim ocRoot = GetOptionalComponentsDirectory(copypePath, archToken)
            If String.IsNullOrWhiteSpace(ocRoot) OrElse Not Directory.Exists(ocRoot) Then Return $"The optional-component folder is missing for {archToken}: {ocRoot}"
            Dim missing = optionalComponents.Where(Function(name) Not File.Exists(Path.Combine(ocRoot, name & ".cab"))).ToList()
            If missing.Count > 0 Then Return "The installed WinPE Add-on is missing required packages: " & String.Join(", ", missing)
        End If
        Return Nothing
    End Function

    Private Async Function PrepareWinPeWorkspaceAsync() As Task(Of Boolean)
        If Directory.Exists(WinPeMountDirectory) AndAlso Not IsDirectoryEmpty(WinPeMountDirectory) Then
            UpdateWinPEStatus("Recovering the previous WinPE mount...", displayAsCreation:=True)
            Dim unmountArguments = $"/Unmount-Image /MountDir:""{WinPeMountDirectory}"" /Discard"
            Await RunUnmountWithLockRecoveryAsync(WinPeMountDirectory, unmountArguments)
        End If
        Await RunDismSimpleAsync("/Cleanup-Mountpoints")
        Await Task.Delay(500)
        If Directory.Exists(WinPeMountDirectory) AndAlso Not IsDirectoryEmpty(WinPeMountDirectory) Then
            MessageBox.Show($"The previous WinPE mount could not be released:{Environment.NewLine}{WinPeMountDirectory}{Environment.NewLine}{Environment.NewLine}Close processes using this folder, then try again.", "WinPE Workspace In Use", MessageBoxButton.OK, MessageBoxImage.Error)
            Return False
        End If
        Return Await ResetWinPeRootAsync()
    End Function

    Private Async Function RetryWinPeMountAsync(bootWimPath As String) As Task(Of (ExitCode As Integer, StdOut As String, StdErr As String))
        UpdateWinPEStatus("Retrying the WinPE mount...", "Cleaning stale mount resources before retrying.", displayAsCreation:=True)
        Dim unmountArguments = $"/Unmount-Image /MountDir:""{WinPeMountDirectory}"" /Discard"
        Await RunUnmountWithLockRecoveryAsync(WinPeMountDirectory, unmountArguments)
        Await RunDismSimpleAsync("/Cleanup-Mountpoints")
        Await Task.Delay(1000)
        Directory.CreateDirectory(WinPeMountDirectory)
        Return Await RunDismSimpleAsync($"/Mount-Image /ImageFile:""{bootWimPath}"" /Index:1 /MountDir:""{WinPeMountDirectory}""")
    End Function

    Private Function IsCopypeArchitectureAvailable(copypeScriptPath As String, archToken As String) As Boolean
        If String.IsNullOrWhiteSpace(copypeScriptPath) OrElse String.IsNullOrWhiteSpace(archToken) Then
            Return False
        End If

        Dim baseDir = Path.GetDirectoryName(copypeScriptPath)
        If String.IsNullOrEmpty(baseDir) Then
            Return False
        End If

        Dim archRoot = Path.Combine(baseDir, archToken)
        Return Directory.Exists(archRoot)
    End Function

    Private Function GetOptionalComponentsDirectory(copypeScriptPath As String, archToken As String) As String
        If String.IsNullOrWhiteSpace(copypeScriptPath) OrElse String.IsNullOrWhiteSpace(archToken) Then
            Return Nothing
        End If

        Dim baseDir = Path.GetDirectoryName(copypeScriptPath)
        If String.IsNullOrEmpty(baseDir) Then
            Return Nothing
        End If

        Return Path.Combine(baseDir, archToken, "WinPE_OCs")
    End Function

    Private Async Function AddOptionalComponentsToWinPeAsync(optionalComponentRoot As String, components As IEnumerable(Of String)) As Task(Of Boolean)
        If components Is Nothing OrElse Not components.Any() Then
            Return True
        End If

        Dim componentsList = NormalizeWinPeOptionalComponents(components)

        ' Save log inside the mounted WinPE image so it's committed with the image
        Dim logPath = GetLogFilePath(WinPeMountDirectory)
        If String.IsNullOrWhiteSpace(logPath) Then
            Debug.WriteLine("Unable to determine WinPE log path. Logging will be skipped.")
        End If

        Dim timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")

        ' Write log header
        WriteToLog(logPath, "")
        WriteToLog(logPath, $"========== WinPE Optional Components Installation - {timestamp} ==========")
        WriteToLog(logPath, $"Architecture: {_selectedWinPeArchitecture}")
        WriteToLog(logPath, $"Language: {_selectedWinPeLanguage}")
        WriteToLog(logPath, $"Total Components: {componentsList.Count}")
        WriteToLog(logPath, "")

        Dim totalComponents = componentsList.Count
        Dim processedCount = 0

        For Each component In componentsList
            Dim trimmedName = component?.Trim()
            If String.IsNullOrEmpty(trimmedName) Then
                Continue For
            End If

            processedCount += 1

            ' Install base component package
            Dim packagePath = Path.Combine(optionalComponentRoot, trimmedName & ".cab")
            If Not File.Exists(packagePath) Then
                Dim errMsg = $"Optional component '{trimmedName}' was not found at:{Environment.NewLine}{packagePath}"
                WriteToLog(logPath, $"[{timestamp}] ERROR: {trimmedName} - Package not found")
                MessageBox.Show(errMsg, "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
                Return False
            End If

            ' Update progress UI - Base component
            UpdateWinPEStatus($"Installing component {processedCount}/{totalComponents}", $"Applying {trimmedName}.cab...", displayAsCreation:=True)

            ' Install base component
            Dim addResult = Await RunDismSimpleAsync($"/Image:""{WinPeMountDirectory}"" /Add-Package /PackagePath:""" & packagePath & """")
            Dim baseStatus = If(addResult.ExitCode = 0, "SUCCESS", $"FAILED (Code: {addResult.ExitCode})")
            WriteToLog(logPath, $"[{timestamp}] BASE: {trimmedName}.cab - {baseStatus}")

            If addResult.ExitCode <> 0 Then
                MessageBox.Show($"Failed to add {trimmedName}:{Environment.NewLine}{addResult.StdErr}", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
                Return False
            End If

            Await Task.Delay(SelectionModeSpinDelayMs)

            ' Install language-specific component if available
            Dim languageCabName = $"{trimmedName}_{_selectedWinPeLanguage}.cab"
            Dim satelliteCab = Path.Combine(optionalComponentRoot, _selectedWinPeLanguage, languageCabName)

            If File.Exists(satelliteCab) Then
                ' Update progress UI - Language component
                UpdateWinPEStatus($"Installing component {processedCount}/{totalComponents}", $"Applying {_selectedWinPeLanguage}\{languageCabName}...", displayAsCreation:=True)

                Dim langResult = Await RunDismSimpleAsync($"/Image:""{WinPeMountDirectory}"" /Add-Package /PackagePath:""" & satelliteCab & """")
                Dim langStatus = If(langResult.ExitCode = 0, "SUCCESS", $"FAILED (Code: {langResult.ExitCode})")
                WriteToLog(logPath, $"[{timestamp}] LANG: {_selectedWinPeLanguage}\{languageCabName} - {langStatus}")

                If langResult.ExitCode <> 0 Then
                    Dim details = If(String.IsNullOrWhiteSpace(langResult.StdErr), langResult.StdOut, langResult.StdErr)
                    MessageBox.Show($"Failed to add the {trimmedName} language package:{Environment.NewLine}{details}", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
                    Return False
                End If

                Await Task.Delay(SelectionModeSpinDelayMs)
            Else
                WriteToLog(logPath, $"[{timestamp}] LANG: {_selectedWinPeLanguage}\{languageCabName} - SKIPPED (not found)")
            End If
        Next

        WriteToLog(logPath, "")
        WriteToLog(logPath, $"========== Installation Complete - {totalComponents} components processed ==========")
        WriteToLog(logPath, "")

        ' Show completion
        UpdateWinPEStatus("Components installed", $"{totalComponents} component(s) with {_selectedWinPeLanguage} language packs", displayAsCreation:=True)

        Await Task.Delay(MonitorCancellationTimeoutMs)

        Return True
    End Function

    Private Async Sub WimImagesListBox_SelectionChanged(sender As Object, e As SelectionChangedEventArgs)
        If _winPeState <> WinPeWizardState.Idle Then
            Return
        End If

        UpdateActionButtonsState()

        Dim selectedItem = TryCast(WimImagesListBox.SelectedItem, ListBoxItem)
        Dim index As Integer
        If selectedItem Is Nothing OrElse Not Integer.TryParse(Convert.ToString(selectedItem.Tag), index) Then
            Interlocked.Increment(_selectedWimDetailGeneration)
            UpdateWindowTitle()
            Return
        End If

        Dim generation = Interlocked.Increment(_selectedWimDetailGeneration)
        UpdateWindowTitle()
        Await LoadSelectedWimDetailsAsync(index, generation)
    End Sub

    Private Async Function LoadSelectedWimDetailsAsync(index As Integer, generation As Integer) As Task
        If String.IsNullOrWhiteSpace(_wimPath) OrElse Not _wimImageMetadata.ContainsKey(index) Then
            Return
        End If

        Dim result = Await RunDismSimpleAsync($"/Get-ImageInfo /ImageFile:""{_wimPath}"" /Index:{index}")
        If result.ExitCode <> 0 OrElse generation <> _selectedWimDetailGeneration Then
            Return
        End If

        Dim selectedItem = TryCast(WimImagesListBox.SelectedItem, ListBoxItem)
        Dim selectedIndex As Integer
        If selectedItem Is Nothing OrElse
           Not Integer.TryParse(Convert.ToString(selectedItem.Tag), selectedIndex) OrElse
           selectedIndex <> index Then
            Return
        End If

        Dim metadata = _wimImageMetadata(index)
        metadata.Edition = GetDismFieldValue(result.StdOut, "Edition")
        metadata.Architecture = GetDismFieldValue(result.StdOut, "Architecture")

        Dim version = GetDismFieldValue(result.StdOut, "Version")
        Dim servicePackBuild = GetDismFieldValue(result.StdOut, "ServicePack Build")
        metadata.Build = FormatWindowsBuild(version, servicePackBuild)

        If String.IsNullOrWhiteSpace(metadata.Edition) Then
            metadata.Edition = If(String.IsNullOrWhiteSpace(metadata.Description), metadata.Name, metadata.Description)
        End If

        UpdateWindowTitle()
    End Function

    Private Shared Function GetDismFieldValue(output As String, fieldName As String) As String
        If String.IsNullOrWhiteSpace(output) Then
            Return Nothing
        End If

        For Each rawLine In output.Split({ControlChars.Cr, ControlChars.Lf}, StringSplitOptions.RemoveEmptyEntries)
            Dim separatorIndex = rawLine.IndexOf(":"c)
            If separatorIndex <= 0 Then
                Continue For
            End If

            Dim key = rawLine.Substring(0, separatorIndex).Trim()
            If String.Equals(key, fieldName, StringComparison.OrdinalIgnoreCase) Then
                Return rawLine.Substring(separatorIndex + 1).Trim()
            End If
        Next

        Return Nothing
    End Function

    Private Shared Function FormatWindowsBuild(version As String, servicePackBuild As String) As String
        If String.IsNullOrWhiteSpace(version) Then
            Return servicePackBuild
        End If

        Dim parts = version.Split("."c)
        If parts.Length >= 4 Then
            Return parts(parts.Length - 2) & "." & parts(parts.Length - 1)
        End If
        If parts.Length >= 3 AndAlso Not String.IsNullOrWhiteSpace(servicePackBuild) Then
            Return parts(parts.Length - 1) & "." & servicePackBuild
        End If

        Return version
    End Function

    Private Sub UpdateActionButtonsState()
        UpdateFastOperationIndicators()

        ' Define whether we should show mounted-state buttons regardless of operation status
        Dim showMountedButtons = _isMounted

        Dim mountPath = GetConfiguredMountDirectory()
        Dim mountDirReady = String.IsNullOrWhiteSpace(mountPath) OrElse Not Directory.Exists(mountPath) OrElse IsDirectoryEmpty(mountPath)

        Dim selCount = WimImagesListBox.SelectedItems.Count
        Dim singleSelected = selCount = 1
        Dim hasWimPath = Not String.IsNullOrEmpty(_wimPath)

        ' ✅ Mount button: Show and enable when items selected, not mounted, and WIM loaded
        If MountActionButton IsNot Nothing Then
            Dim shouldShow = (selCount > 0 OrElse mountDirReady) AndAlso Not _isMounted AndAlso hasWimPath
            MountActionButton.Visibility = If(shouldShow, Visibility.Visible, Visibility.Collapsed)
            MountActionButton.IsEnabled = selCount > 0 AndAlso Not _isMounted AndAlso hasWimPath
        End If

        ' Export-Image is supported for WIM/ESD sources, but not FFU.
        If ExportImageButton IsNot Nothing Then
            Dim shouldShow = ((selCount > 0 AndAlso singleSelected) OrElse showMountedButtons) AndAlso hasWimPath AndAlso Not IsSelectedFfu
            ExportImageButton.Visibility = If(shouldShow, Visibility.Visible, Visibility.Collapsed)
            ExportImageButton.IsEnabled = shouldShow
        End If

        ' ✅ Export Drivers button: Show when selected OR mounted, always enabled when visible
        If ExportDriversButton IsNot Nothing Then
            Dim shouldShow = ((selCount > 0 AndAlso singleSelected) OrElse showMountedButtons) AndAlso hasWimPath
            ExportDriversButton.Visibility = If(shouldShow, Visibility.Visible, Visibility.Collapsed)
            ExportDriversButton.IsEnabled = True ' ✅ Always enabled when visible
        End If

        ' ✅ Add Drivers button: Show when selected OR mounted, always enabled when visible
        If AddDriversButton IsNot Nothing Then
            Dim shouldShow = ((selCount > 0 AndAlso singleSelected) OrElse showMountedButtons) AndAlso hasWimPath
            AddDriversButton.Visibility = If(shouldShow, Visibility.Visible, Visibility.Collapsed)
            AddDriversButton.IsEnabled = True ' ✅ Always enabled when visible
        End If

        ' ✅ Apply Updates button: Show when selected OR mounted, always enabled when visible
        If ApplyUpdatesButton IsNot Nothing Then
            Dim shouldShow = ((selCount > 0 AndAlso singleSelected) OrElse showMountedButtons) AndAlso hasWimPath
            ApplyUpdatesButton.Visibility = If(shouldShow, Visibility.Visible, Visibility.Collapsed)
            ApplyUpdatesButton.IsEnabled = True ' ✅ Always enabled when visible
        End If

        ' ✅ Unmount button: Show when mounted, always enabled when visible
        If UnmountActionButton IsNot Nothing Then
            Dim shouldShow = showMountedButtons AndAlso Not IsDirectoryEmpty(mountPath)
            UnmountActionButton.Visibility = If(shouldShow, Visibility.Visible, Visibility.Collapsed)
            UnmountActionButton.IsEnabled = True ' ✅ Always enabled when visible
        End If

        ' ✅ Open Mount Folder button: Always enabled when visible
        UpdateOpenMountFolderButtonState()
    End Sub

    Private Sub UpdateFastOperationIndicators()
        Dim lightning = ChrW(&H26A1)

        If AddDriversButton IsNot Nothing Then
            Dim fastPrefix = If(_isMounted, String.Empty, lightning & " ")
            Dim currentText = "Add Drivers"
            AddDriversButton.Content = fastPrefix & currentText
        End If

        If ApplyUpdatesButton IsNot Nothing Then
            Dim fastPrefix = If(_isMounted, String.Empty, lightning & " ")
            Dim currentText = "Apply Updates"
            ApplyUpdatesButton.Content = fastPrefix & currentText
        End If
    End Sub

    Private Async Sub ExportImageButton_Click(sender As Object, e As RoutedEventArgs)
        If Not ValidateSingleSelection("export") Then
            Return
        End If

        DisableAllControls() ' ✅ Updated






        Try
            Await ExportSelectedImageAsync()
        Finally
            EnableAllControls() ' ✅ Updated
        End Try
    End Sub

    Private Async Sub BuildWimFromSwmButton_Click(sender As Object, e As RoutedEventArgs)
        If _operationInProgress Then
            MessageBox.Show("Please wait for the current operation to complete.", "Operation In Progress", MessageBoxButton.OK, MessageBoxImage.Information)
            Return
        End If

        Dim sourceDialog As New OpenFileDialog() With {
            .Filter = "Split Windows Images (*.swm)|*.swm",
            .Title = "Select the First SWM Segment",
            .CheckFileExists = True,
            .Multiselect = False
        }

        If sourceDialog.ShowDialog() <> True Then
            Return
        End If

        Dim sourcePath = sourceDialog.FileName
        Dim sourceDirectory = Path.GetDirectoryName(sourcePath)
        Dim sourceName = Path.GetFileNameWithoutExtension(sourcePath)
        If String.IsNullOrWhiteSpace(sourceDirectory) OrElse String.IsNullOrWhiteSpace(sourceName) Then
            MessageBox.Show("The selected SWM path is invalid.", "Build WIM", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End If

        Dim swmPattern = sourceName & "*.swm"
        Dim swmFiles As String()
        Try
            swmFiles = Directory.GetFiles(sourceDirectory, swmPattern, SearchOption.TopDirectoryOnly)
        Catch ex As Exception
            MessageBox.Show($"Unable to inspect the SWM folder:{Environment.NewLine}{ex.Message}", "Build WIM", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End Try

        If swmFiles.Length < 2 Then
            MessageBox.Show("A matching split image set was not found. Select the first SWM segment, such as install.swm, so the app can include install*.swm.", "Build WIM", MessageBoxButton.OK, MessageBoxImage.Warning)
            Return
        End If

        Dim destinationDialog As New SaveFileDialog() With {
            .Filter = "WIM Images (*.wim)|*.wim",
            .Title = "Save Combined WIM",
            .InitialDirectory = sourceDirectory,
            .FileName = sourceName & ".wim",
            .DefaultExt = "wim",
            .AddExtension = True,
            .OverwritePrompt = True
        }

        If destinationDialog.ShowDialog() <> True Then
            Return
        End If

        DisableAllControls()
        Try
            Await BuildWimFromSwmAsync(sourcePath, Path.Combine(sourceDirectory, swmPattern), swmFiles, destinationDialog.FileName)
        Finally
            EnableAllControls()
        End Try
    End Sub

    Private Async Function BuildWimFromSwmAsync(sourcePath As String,
                                                swmPatternPath As String,
                                                swmFiles As String(),
                                                destinationPath As String) As Task
        If Not IsAdministrator() Then
            MessageBox.Show("Administrator privileges are required to build a WIM image.", "Build WIM", MessageBoxButton.OK, MessageBoxImage.Warning)
            Return
        End If

        If File.Exists(destinationPath) Then
            Try
                File.Delete(destinationPath)
            Catch ex As Exception
                MessageBox.Show($"The existing destination file could not be replaced:{Environment.NewLine}{ex.Message}", "Build WIM", MessageBoxButton.OK, MessageBoxImage.Error)
                Return
            End Try
        End If

        Try
            _expectedMountSizeBytes = swmFiles.Sum(Function(filePath) New FileInfo(filePath).Length)
        Catch ex As Exception
            MessageBox.Show($"Unable to read the SWM image sizes:{Environment.NewLine}{ex.Message}", "Build WIM", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End Try

        PrepareExportProgressUi()
        If MountSizeProgressTextDetail IsNot Nothing Then
            MountSizeProgressTextDetail.Text = $"Combining {swmFiles.Length} SWM files..."
        End If

        _mountMonitorCts = New CancellationTokenSource()
        Dim monitorTask = MonitorExportProgressAsync(destinationPath, _mountMonitorCts.Token)
        Dim args = $"/Export-Image /SourceImageFile:""{sourcePath}"" /SWMFile:""{swmPatternPath}"" /SourceIndex:1 /DestinationImageFile:""{destinationPath}"" /Compress:max /CheckIntegrity"
        ShowMountDebugInfo(args)

        Dim result = Await RunDismSimpleAsync(args)

        _mountMonitorCts.Cancel()
        Try
            Await Task.WhenAny(monitorTask, Task.Delay(MonitorCancellationTimeoutMs))
        Catch ex As OperationCanceledException
        End Try

        If result.ExitCode <> 0 Then
            Dim details = If(String.IsNullOrWhiteSpace(result.StdErr), result.StdOut, result.StdErr)
            MessageBox.Show($"WIM build failed (code {result.ExitCode}):{Environment.NewLine}{details}", "Build WIM", MessageBoxButton.OK, MessageBoxImage.Error)
            ResetMountProgressUi()
            Return
        End If

        If MountSizeProgressText IsNot Nothing Then
            MountSizeProgressText.Text = "100%"
            MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
        End If
        If MountSizeProgressTextDetail IsNot Nothing Then
            MountSizeProgressTextDetail.Text = "WIM build complete"
        End If

        Await Task.Delay(SuccessDisplayDelayMs)

        If MountSizeProgressText IsNot Nothing Then
            MountSizeProgressText.Foreground = New SolidColorBrush(Color.FromRgb(&HCC, &HCC, &HCC))
        End If
        ResetMountProgressUi()

        MessageBox.Show($"The combined WIM was created successfully:{Environment.NewLine}{destinationPath}", "Build WIM", MessageBoxButton.OK, MessageBoxImage.Information)
    End Function

    Private Async Function ExportSelectedImageAsync() As Task
        If Not IsAdministrator() Then
            MessageBox.Show("Administrator privileges required.", "DISM", MessageBoxButton.OK, MessageBoxImage.Warning)
            Return
        End If

        If IsSelectedFfu Then
            MessageBox.Show("FFU images cannot be exported as WIM indexes. Mount the FFU to service it or extract drivers.", "DISM", MessageBoxButton.OK, MessageBoxImage.Information)
            Return
        End If

        Dim idx As Integer
        If Not TryGetSelectedIndex(idx) Then
            MessageBox.Show("Could not parse selected index.", "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End If

        ' Show Save File Dialog
        Dim saveDialog As New SaveFileDialog() With {
            .Filter = "WIM Images|*.wim",
            .Title = "Export Image As",
            .FileName = $"exported_index{idx}.wim",
            .DefaultExt = "wim",
            .AddExtension = True
        }

        If saveDialog.ShowDialog() <> True Then
            Return ' User cancelled
        End If

        Dim destinationPath = saveDialog.FileName

        ' Check if file already exists (SaveFileDialog should handle this, but double-check)
        If File.Exists(destinationPath) Then
            Dim overwrite = MessageBox.Show($"File already exists. Overwrite?{Environment.NewLine}{destinationPath}",
                                   "Confirm Overwrite",
                                   MessageBoxButton.YesNo,
                                   MessageBoxImage.Question,
                                   MessageBoxResult.No)
            If overwrite = MessageBoxResult.No Then
                Return
            End If
            Try
                File.Delete(destinationPath)
            Catch ex As Exception
                MessageBox.Show($"Could not delete existing file:{Environment.NewLine}{ex.Message}",
                              "Error",
                              MessageBoxButton.OK,
                              MessageBoxImage.Error)
                Return
            End Try
        End If

        ' Get expected size for progress monitoring
        If Not _imageSizes.TryGetValue(idx, _expectedMountSizeBytes) Then
            _expectedMountSizeBytes = 0
        End If

        PrepareExportProgressUi()

        ' Start monitoring export progress
        _mountMonitorCts = New CancellationTokenSource()
        Dim monitorTask = MonitorExportProgressAsync(destinationPath, _mountMonitorCts.Token)

        ' Run DISM export command
        Dim args = String.Format("/Export-Image /SourceImageFile:""{0}"" /SourceIndex:{1} /DestinationImageFile:""{2}""", _wimPath, idx, destinationPath)
        ShowMountDebugInfo(args)
        Dim result = Await RunDismSimpleAsync(args)

        ' Stop monitoring
        _mountMonitorCts.Cancel()
        Try
            Await Task.WhenAny(monitorTask, Task.Delay(2000))
        Catch
            ' Ignore cancellation exceptions
        End Try

        If result.ExitCode = 0 Then
            ' Show success notification
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Text = "100%"
                MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
                MountSizeProgressTextDetail.Text = "Export complete"
            End If

            ' Wait 3 seconds to show success
            Await Task.Delay(3000)

            ' Reset text color before hiding
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Foreground = New SolidColorBrush(Color.FromRgb(&HCC, &HCC, &HCC))
            End If

            ResetMountProgressUi()
        Else
            MessageBox.Show($"Export failed (code {result.ExitCode}):{Environment.NewLine}{result.StdErr}",
                   "DISM",
                   MessageBoxButton.OK,
                   MessageBoxImage.Error)
            ResetMountProgressUi()
        End If
    End Function

    Private Sub PrepareExportProgressUi()
        ResetProgressTracking()

        Dim est = If(_expectedMountSizeBytes > 0, FormatBytes(_expectedMountSizeBytes), "Unknown")
        SetProgressText("0%", $"0 / {est}")
    End Sub

    ' OPTIMIZED: Monitor export progress with file size tracking
    Private Async Function MonitorExportProgressAsync(exportFilePath As String, ct As CancellationToken) As Task
        Dim lastSize As Long = 0
        Dim unchangedCount As Integer = 0

        While Not ct.IsCancellationRequested
            Dim sz As Long = 0

            If File.Exists(exportFilePath) Then
                Try
                    ' Direct file size access on thread pool
                    sz = Await Task.Run(Function()
                                            Try
                                                Return New FileInfo(exportFilePath).Length
                                            Catch
                                                Return 0L
                                            End Try
                                        End Function, ct)
                Catch ex As OperationCanceledException
                    Exit While
                Catch
                    ' Continue monitoring even if file access fails
                End Try
            End If

            ' Detect stalled export
            If sz = lastSize AndAlso sz > 0 Then
                unchangedCount += 1
            Else
                unchangedCount = 0
                lastSize = sz
            End If

            ' Non-blocking UI update
            Await Dispatcher.InvokeAsync(Sub() UpdateExportSizeProgress(sz),
                                          DispatcherPriority.Background)

            ' Adaptive delay
            Dim delayMs = If(unchangedCount > 5, 2000, 500)

            Try
                Await Task.Delay(delayMs, ct)
            Catch ex As OperationCanceledException
                Exit While
            End Try
        End While

        ' Final update
        If Not ct.IsCancellationRequested AndAlso File.Exists(exportFilePath) Then
            Dim finalSize = Await Task.Run(Function() New FileInfo(exportFilePath).Length)
            Await Dispatcher.InvokeAsync(Sub() UpdateExportSizeProgress(finalSize))
        End If
    End Function

    ' OPTIMIZED: Update export progress with debouncing
    Private Sub UpdateExportSizeProgress(bytesCopied As Long)
        ' No need for CheckAccess - caller ensures we're on UI thread
        If MountSizeProgressText Is Nothing OrElse MountSizeProgressTextDetail Is Nothing Then
            Return
        End If

        If _expectedMountSizeBytes <= 0 Then
            ' Only update if changed significantly
            If Math.Abs(bytesCopied - _lastReportedBytes) > 1048576 Then
                MountSizeProgressTextDetail.Text = $"{FormatBytes(bytesCopied)} / Unknown"
                _lastReportedBytes = bytesCopied
            End If
            Return
        End If

        Dim pct = CInt(Math.Min(100.0, (bytesCopied * 100.0) / _expectedMountSizeBytes))

        ' Debounce updates
        If pct <> _lastReportedPercentage OrElse
   Math.Abs(bytesCopied - _lastReportedBytes) > (_expectedMountSizeBytes \ 100) Then

            MountSizeProgressText.Text = $"{pct}%"
            MountSizeProgressTextDetail.Text = $"{FormatBytes(bytesCopied)} / {FormatBytes(_expectedMountSizeBytes)}"

            _lastReportedPercentage = pct
            _lastReportedBytes = bytesCopied
        End If
    End Sub

    ' ==================== ENHANCED: ADD DRIVERS FUNCTIONALITY WITH SELECTION UI ====================

    ' Fields for driver/update selection
    'Private _selectedDriverFiles As New List(Of String)()
    'Private _selectedUpdateFiles As New List(Of String)()
    'Private _driverSelectionMode As Boolean = False
    'Private _updateSelectionMode As Boolean = False

    Private Async Sub AddDriversButton_Click(sender As Object, e As RoutedEventArgs)
        If Not ValidateSingleSelection("add drivers") Then
            Return
        End If

        DisableAllControls()

        Try
            Await AddDriversAsync()
        Finally
            EnableAllControls()
            RestoreMountButtonState()
        End Try
    End Sub

    Private Async Function AddDriversAsync() As Task
        If Not IsAdministrator() Then
            MessageBox.Show("Administrator privileges required.", "DISM", MessageBoxButton.OK, MessageBoxImage.Warning)
            Return
        End If

        Dim idx As Integer
        If Not TryGetSelectedIndex(idx) Then
            MessageBox.Show("Could not parse selected index.", "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End If

        ' Show folder dialog for driver source
        Dim folderDialog As New WinForms.FolderBrowserDialog() With {
            .Description = "Select folder containing drivers (.inf files)",
            .ShowNewFolderButton = True
        }

        If folderDialog.ShowDialog() <> WinForms.DialogResult.OK Then
            Return
        End If

        Dim driverSourcePath = folderDialog.SelectedPath

        If String.IsNullOrWhiteSpace(driverSourcePath) OrElse Not Directory.Exists(driverSourcePath) Then
            MessageBox.Show("Invalid driver source path selected.", "Error", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End If

        ' Scan for .inf files in folder and subfolders
        Dim infFiles As String()
        Try
            infFiles = Await Task.Run(Function() Directory.GetFiles(driverSourcePath, "*.inf", SearchOption.AllDirectories))
        Catch ex As Exception
            MessageBox.Show($"Failed to scan for driver files:{Environment.NewLine}{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End Try

        If infFiles.Length = 0 Then
            MessageBox.Show("No .inf driver files found in the selected folder.", "DISM", MessageBoxButton.OK, MessageBoxImage.Information)
            Return
        End If

        ' Show selection UI and wait for user to select files
        Dim selectedDrivers = Await ShowDriverSelectionUIAsync(infFiles)

        If selectedDrivers Is Nothing OrElse selectedDrivers.Count = 0 Then
            ' User cancelled or selected nothing
            Return
        End If

        Dim driverCount = selectedDrivers.Count

        ' Check if we need to mount the image
        Dim hadExistingMount = _isMounted
        Dim needsMount = Not hadExistingMount
        Dim mountPath As String = Nothing
        If Not EnsureMountDirectory(mountPath) Then
            Return
        End If

        Dim driversAdded As Boolean = False
        Try
            DisableMountControls()

            ' Mount image if not already mounted
            If needsMount Then
                If Not Await MountImageForOperationAsync(mountPath, idx, False) Then
                    MessageBox.Show("Failed to mount image. Add drivers cancelled.", "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
                    UpdateMountDirState()
                    Return
                End If
            End If

            ' Add selected drivers
            Await AddDriversToMountAsync(mountPath, selectedDrivers.ToArray())
            driversAdded = True

            ' Load and display log file while the image is still mounted
            Await LoadAndDisplayLogFileAsync(mountPath)

            ' Unmount if we mounted it
            If needsMount Then
                ShowOperationSummaryStatus("Drivers added", $"{driverCount} driver(s) applied. Committing and unmounting temporary mount...")
                Await UnmountAfterOperationAsync(mountPath, True)
            End If

        Catch ex As Exception
            MessageBox.Show($"Error during driver addition:{Environment.NewLine}{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error)
            ResetMountProgressUi()
        Finally
            UpdateMountDirState()
        End Try

        If driversAdded AndAlso hadExistingMount AndAlso _isMounted Then
            Await PromptMountedImageDismountAsync(mountPath)
        End If
    End Function

    ' Show driver selection UI with Select All, Start, Cancel buttons
    Private Async Function ShowDriverSelectionUIAsync(infFiles As String()) As Task(Of List(Of String))
        Return Await Task.Run(Function()
                                  Dim selectedFiles As List(Of String) = Nothing

                                  Dispatcher.Invoke(Sub()
                                                        ' Populate listbox with driver filenames
                                                        Log_read_out.Items.Clear()

                                                        For Each infFile In infFiles
                                                            Dim fileName = Path.GetFileName(infFile)
                                                            Dim item As New ListBoxItem With {
                                                                .Content = fileName,
                                                                .Tag = infFile
                                                            }
                                                            Log_read_out.Items.Add(item)
                                                        Next

                                                        ' Enable multiple selection
                                                        Log_read_out.SelectionMode = SelectionMode.Multiple
                                                        Log_read_out.Visibility = Visibility.Visible
                                                        _driverSelectionMode = True

                                                        ' Show Select All, Start, Cancel buttons
                                                        ShowDriverSelectionControls(True)
                                                    End Sub)

                                  ' Wait for user to make selection
                                  While _driverSelectionMode
                                      Thread.Sleep(SelectionModeSpinDelayMs)
                                  End While

                                  ' Return selected files
                                  Dispatcher.Invoke(Sub()
                                                        selectedFiles = New List(Of String)(_selectedDriverFiles)
                                                        _selectedDriverFiles.Clear()

                                                        ' Hide selection UI
                                                        Log_read_out.Visibility = Visibility.Collapsed
                                                        ShowDriverSelectionControls(False)
                                                    End Sub)

                                  Return selectedFiles
                              End Function)
    End Function

    ' Show/hide driver selection control buttons
    Private Sub ShowDriverSelectionControls(show As Boolean)
        If show Then
            If SelectAllDriversButton IsNot Nothing Then
                SelectAllDriversButton.Visibility = Visibility.Visible
                SelectAllDriversButton.IsEnabled = True
            End If

            If StartDriverProcessButton IsNot Nothing Then
                StartDriverProcessButton.Visibility = Visibility.Visible
                StartDriverProcessButton.IsEnabled = True
            End If

            If CancelDriverProcessButton IsNot Nothing Then
                CancelDriverProcessButton.Visibility = Visibility.Visible
                CancelDriverProcessButton.IsEnabled = True
            End If
        Else
            If SelectAllDriversButton IsNot Nothing Then
                SelectAllDriversButton.Visibility = Visibility.Collapsed
            End If

            If StartDriverProcessButton IsNot Nothing Then
                StartDriverProcessButton.Visibility = Visibility.Collapsed
            End If

            If CancelDriverProcessButton IsNot Nothing Then
                CancelDriverProcessButton.Visibility = Visibility.Collapsed
            End If
        End If
    End Sub

    ' Select All button click handler for drivers
    Private Sub SelectAllDriversButton_Click(sender As Object, e As RoutedEventArgs)
        If Log_read_out IsNot Nothing Then
            Log_read_out.SelectAll()
        End If
    End Sub

    ' Start driver process button click handler
    Private Sub StartDriverProcessButton_Click(sender As Object, e As RoutedEventArgs)
        If Log_read_out IsNot Nothing AndAlso Log_read_out.SelectedItems.Count > 0 Then
            ' Collect selected files
            _selectedDriverFiles.Clear()
            For Each item As ListBoxItem In Log_read_out.SelectedItems
                If item.Tag IsNot Nothing Then
                    _selectedDriverFiles.Add(item.Tag.ToString())
                End If
            Next

            ' Exit selection mode
            _driverSelectionMode = False
        Else
            MessageBox.Show("Please select at least one driver file.", "No Selection", MessageBoxButton.OK, MessageBoxImage.Information)
        End If
    End Sub

    ' Cancel driver process button click handler
    Private Sub CancelDriverProcessButton_Click(sender As Object, e As RoutedEventArgs)
        _selectedDriverFiles.Clear()
        _driverSelectionMode = False
    End Sub

    ' Add selected drivers to mounted image
    Private Async Function AddDriversToMountAsync(mountPath As String, infFiles As String()) As Task
        If infFiles Is Nothing OrElse infFiles.Length = 0 Then
            Return
        End If

        Dim logPath = GetLogFilePath(mountPath)
        Dim timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")

        ' Write log header
        WriteToLog(logPath, "")
        WriteToLog(logPath, $"========== Add Drivers Operation - {timestamp} ==========")

        Dim totalDrivers = infFiles.Length
        Dim processedCount = 0

        For Each infFile In infFiles
            processedCount += 1
            Dim driverName = Path.GetFileName(infFile)

            ' Update progress UI
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Text = $"{processedCount}/{totalDrivers}"
            End If

            If MountSizeProgressTextDetail IsNot Nothing Then
                MountSizeProgressTextDetail.Text = $"Adding: {driverName}"
            End If

            ' Make progress visible
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Visibility = Visibility.Visible
            End If
            If MountSizeProgressTextDetail IsNot Nothing Then
                MountSizeProgressTextDetail.Visibility = Visibility.Visible
            End If

            ' Add driver using DISM
            Dim args = $"/Image:""" & mountPath & """ /Add-Driver /Driver:""" & infFile & """ "
            Dim result = Await RunDismSimpleAsync(args)

            ' Log result
            Dim status = If(result.ExitCode = 0, "SUCCESS", $"FAILED (Code: {result.ExitCode})")
            Dim logEntry = $"[{timestamp}] DRIVER: {driverName} - {status}"
            WriteToLog(logPath, logEntry)

            ' Small delay to show each driver being processed
            Await Task.Delay(SelectionModeSpinDelayMs)
        Next

        WriteToLog(logPath, $"========== Total Drivers Processed: {totalDrivers} ==========")
        WriteToLog(logPath, "")

        ' Show completion
        If MountSizeProgressText IsNot Nothing Then
            MountSizeProgressText.Text = "Complete"
            MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
        End If

        If MountSizeProgressTextDetail IsNot Nothing Then
            MountSizeProgressTextDetail.Text = $"{totalDrivers} driver(s) processed"
        End If

        Await Task.Delay(SuccessDisplayDelayMs)

        ' Reset text color
        If MountSizeProgressText IsNot Nothing Then
            MountSizeProgressText.Foreground = New SolidColorBrush(Color.FromRgb(&HCC, &HCC, &HCC))
        End If

        ResetMountProgressUi()
    End Function

    ' Prompt user to decide how to handle an already-mounted image after operations
    Private Async Function PromptMountedImageDismountAsync(mountPath As String) As Task
        If String.IsNullOrWhiteSpace(mountPath) OrElse Not _isMounted Then
            Return
        End If

        Dim message = "The image was already mounted before this operation." & Environment.NewLine &
                      "Would you like to dismount it now?" & Environment.NewLine &
                      "Yes = Commit & Dismount" & Environment.NewLine &
                      "No = Discard & Dismount" & Environment.NewLine &
                      "Cancel = Keep Mounted"

        Dim choice = MessageBox.Show(message,
                                     "Mounted Image",
                                     MessageBoxButton.YesNoCancel,
                                     MessageBoxImage.Question,
                                     MessageBoxResult.Cancel)

        Select Case choice
            Case MessageBoxResult.Yes
                Await UnmountAfterOperationAsync(mountPath, True)
            Case MessageBoxResult.No
                Await UnmountAfterOperationAsync(mountPath, False)
            Case Else
                ' Keep mounted so the user can review or manually unmount later
                UpdateMountUi()
        End Select
    End Function

    ' ==================== WINPE WORKFLOW ====================

    Private Async Sub CreateWinPE_Click(sender As Object, e As RoutedEventArgs)
        If _operationInProgress Then
            MessageBox.Show("Finish the current operation before creating WinPE.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Information)
            Return
        End If

        If _winPeState <> WinPeWizardState.Idle Then
            MessageBox.Show("WinPE creation wizard is already active.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Information)
            Return
        End If

        ' Check if Windows ADK PE Add-on is installed before starting wizard
        Dim copypePath = Await Task.Run(Function() LocateCopypeScript())
        If String.IsNullOrEmpty(copypePath) Then
            ' ADK not found - show installation dialog
            Dim adkDialog As New AdkInstallationWindow With {
                .Owner = Me
            }

            ' Subscribe to status updates for real installation
            AddHandler adkDialog.StatusChanged, Sub(header As String, detail As String)
                                                    Dispatcher.InvokeAsync(Sub()
                                                                               If MountSizeProgressText IsNot Nothing Then
                                                                                   MountSizeProgressText.Text = header
                                                                                   MountSizeProgressText.Visibility = Visibility.Visible
                                                                               End If
                                                                               If MountSizeProgressTextDetail IsNot Nothing Then
                                                                                   MountSizeProgressTextDetail.Text = detail
                                                                                   MountSizeProgressTextDetail.Visibility = Visibility.Visible
                                                                               End If
                                                                           End Sub)
                                                End Sub

            ' ✅ Subscribe to DISM indicator events
            AddHandler adkDialog.DismIndicatorStart, Sub() StartDismIndicator()
            AddHandler adkDialog.DismIndicatorStop, Sub() StopDismIndicator()

            Dim dialogResult = adkDialog.ShowDialog()

            ' If installation was successful, check again
            If adkDialog.InstallationSuccessful Then
                copypePath = Await Task.Run(Function() LocateCopypeScript())

                If String.IsNullOrEmpty(copypePath) Then
                    MessageBox.Show(
                        "Windows ADK PE Add-on was installed but copype.cmd could not be located." & Environment.NewLine & Environment.NewLine &
                        "Please restart the application and try again.",
                        "WinPE",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning)

                    ' Update status
                    If MountSizeProgressText IsNot Nothing Then
                        MountSizeProgressText.Text = "Restart Required"
                    End If
                    If MountSizeProgressTextDetail IsNot Nothing Then
                        MountSizeProgressTextDetail.Text = "Please restart the application to use WinPE creation"
                    End If

                    ' Hide after delay
                    Await Task.Delay(5000)
                    ResetMountProgressUi()
                    Return
                Else
                    ' Update status on success
                    If MountSizeProgressText IsNot Nothing Then
                        MountSizeProgressText.Text = "ADK Ready"
                        MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
                    End If
                    If MountSizeProgressTextDetail IsNot Nothing Then
                        MountSizeProgressTextDetail.Text = "Windows ADK PE Add-on is now available"
                    End If

                    ' Hide after delay
                    Await Task.Delay(3000)
                    If MountSizeProgressText IsNot Nothing Then
                        MountSizeProgressText.Foreground = New SolidColorBrush(Color.FromRgb(&HCC, &HCC, &HCC))
                    End If
                    ResetMountProgressUi()
                End If
            Else
                ' User cancelled or installation failed
                If MountSizeProgressText IsNot Nothing Then
                    MountSizeProgressText.Text = "Installation Cancelled"
                End If
                If MountSizeProgressTextDetail IsNot Nothing Then
                    MountSizeProgressTextDetail.Text = "Windows ADK is required to create WinPE images"
                End If

                ' Hide after delay
                Await Task.Delay(3000)
                ResetMountProgressUi()
                Return
            End If
        End If

        If _labPeManifest IsNot Nothing Then
            Dim prompt = $"A WinPE image for {_labPeManifest.Architecture} already exists (generated {_labPeManifest.GeneratedOn}).{Environment.NewLine}Overwrite it?"
            Dim result = MessageBox.Show(prompt, "Existing WinPE", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            If result <> MessageBoxResult.Yes Then
                Return
            End If
        End If

        EnterWinPeArchitectureSelection()
    End Sub

    Private Sub WinPENextButton_Click(sender As Object, e As RoutedEventArgs)
        If _winPeState <> WinPeWizardState.SelectingArchitecture Then
            Return
        End If

        Dim selectedItem = TryCast(WimImagesListBox.SelectedItem, ListBoxItem)
        Dim architecture = TryCast(selectedItem?.Tag, String)
        If String.IsNullOrWhiteSpace(architecture) Then
            MessageBox.Show("Select an architecture to continue.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Information)
            Return
        End If

        _selectedWinPeArchitecture = architecture
        _selectedOptionalComponents.Clear()

        ShowOptionalComponentSelection()
    End Sub

    Private Async Sub WinPEFinishButton_Click(sender As Object, e As RoutedEventArgs)
        If _winPeState <> WinPeWizardState.SelectingOptionalComponents Then
            Return
        End If

        If String.IsNullOrWhiteSpace(_selectedWinPeArchitecture) Then
            MessageBox.Show("Select an architecture before creating WinPE.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Information)
            Return
        End If

        ' Collect components in the order they appear in Log_read_out
        Dim orderedComponents As New List(Of String)()
        If Log_read_out IsNot Nothing Then
            For Each item In Log_read_out.Items
                Dim componentName = TryCast(item, String)
                If Not String.IsNullOrWhiteSpace(componentName) Then
                    orderedComponents.Add(componentName)
                End If
            Next
        End If

        ' Store ordered components for installation
        _selectedOptionalComponents.Clear()
        _selectedOptionalComponents.AddRange(orderedComponents)
        _includeDeploymentScripts = _userSettings.IncludeDeploymentScripts

        ' Disable wizard controls during WinPE creation
        WinPEFinishButton.IsEnabled = False
        If WinPECancelButton IsNot Nothing Then
            WinPECancelButton.IsEnabled = False
        End If
        If WimImagesListBox IsNot Nothing Then
            WimImagesListBox.IsEnabled = False
        End If
        If Log_read_out IsNot Nothing Then
            Log_read_out.IsEnabled = False
        End If
        If WinPELanguageComboBox IsNot Nothing Then
            WinPELanguageComboBox.IsEnabled = False
        End If

        Try
            Dim created = Await CreateWinPeImageAsync(_selectedWinPeArchitecture)
            If created Then
                MessageBox.Show($"WinPE {_selectedWinPeArchitecture.ToUpperInvariant()} image created at:{Environment.NewLine}{WinPeRootDirectory}", "WinPE", MessageBoxButton.OK, MessageBoxImage.Information)
                ExitWinPeWizard()
                RefreshLabPeManifest()
            End If
        Catch ex As Exception
            MessageBox.Show("Unable to create WinPE: " & ex.Message, "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
        Finally
            ' Re-enable wizard controls after operation completes
            WinPEFinishButton.IsEnabled = True
            If WinPECancelButton IsNot Nothing Then
                WinPECancelButton.IsEnabled = True
            End If
            If WimImagesListBox IsNot Nothing Then
                WimImagesListBox.IsEnabled = True
            End If
            If Log_read_out IsNot Nothing Then
                Log_read_out.IsEnabled = True
            End If
            If WinPELanguageComboBox IsNot Nothing Then
                WinPELanguageComboBox.IsEnabled = True
            End If
        End Try
    End Sub

    Private Sub WinPECancelButton_Click(sender As Object, e As RoutedEventArgs)
        If _winPeState = WinPeWizardState.Idle Then
            Return
        End If

        ExitWinPeWizard()
    End Sub

    Private Sub EnterWinPeArchitectureSelection()
        _winPeState = WinPeWizardState.SelectingArchitecture
        UpdateWorkspaceFolderControlsState()
        BackupListState()
        HideActionButtonsForWinPe()
        ShowWinPeWizardButtons(showNext:=True, showFinish:=False)

        If WimImagesListBox IsNot Nothing Then
            Dim copypePath = LocateCopypeScript()
            Dim availableArchitectures = _winPeArchitectures.Where(Function(arch) IsCopypeArchitectureAvailable(copypePath, MapToCopypeArchitecture(arch))).ToList()
            WimImagesListBox.SelectionMode = SelectionMode.Single
            WimImagesListBox.Items.Clear()
            For Each arch In availableArchitectures
                Dim item As New ListBoxItem With {
                    .Content = $"Architecture: {arch.ToUpperInvariant()}",
                    .Tag = arch
                }
                WimImagesListBox.Items.Add(item)
            Next
            WimImagesListBox.Visibility = Visibility.Visible

            If availableArchitectures.Count = 0 Then
                MessageBox.Show("The installed Windows ADK WinPE Add-on does not contain a supported architecture. Repair or reinstall the WinPE Add-on and try again.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
                ExitWinPeWizard()
                Return
            End If
        End If

        If Log_read_out IsNot Nothing Then
            Log_read_out.Items.Clear()
            Log_read_out.Visibility = Visibility.Collapsed
        End If
    End Sub

    Private Sub ShowOptionalComponentSelection()
        _winPeState = WinPeWizardState.SelectingOptionalComponents
        ShowWinPeWizardButtons(showNext:=False, showFinish:=True)

        ' Dynamically discover available optional components from ADK
        Dim copypePath = LocateCopypeScript()
        Dim discoveredOCs As List(Of String) = Nothing
        Dim availableLanguages As List(Of String) = Nothing

        If Not String.IsNullOrEmpty(copypePath) Then
            Dim archToken = MapToCopypeArchitecture(_selectedWinPeArchitecture)
            Dim ocDirectory = GetOptionalComponentsDirectory(copypePath, archToken)

            If Not String.IsNullOrEmpty(ocDirectory) AndAlso Directory.Exists(ocDirectory) Then
                discoveredOCs = DiscoverOptionalComponents(ocDirectory)
                availableLanguages = DiscoverAvailableLanguages(ocDirectory)
            End If
        End If

        ' Fallback to hardcoded list if discovery fails
        If discoveredOCs Is Nothing OrElse discoveredOCs.Count = 0 Then
            If Not _winPeOptionalComponents.TryGetValue(_selectedWinPeArchitecture, discoveredOCs) Then
                discoveredOCs = _winPeOptionalComponents(_winPeArchitectures.First())
            End If
        End If

        ' Populate available components in WimImagesListBox
        If WimImagesListBox IsNot Nothing Then
            WimImagesListBox.SelectionMode = SelectionMode.Single
            WimImagesListBox.Items.Clear()
            For Each ocName In discoveredOCs
                Dim item As New ListBoxItem With {
                    .Content = ocName,
                    .Tag = ocName
                }
                WimImagesListBox.Items.Add(item)
            Next
        End If

        ' Populate language dropdown
        If WinPELanguageComboBox IsNot Nothing Then
            WinPELanguageComboBox.Items.Clear()

            If availableLanguages IsNot Nothing AndAlso availableLanguages.Count > 0 Then
                For Each lang In availableLanguages
                    Dim comboItem As New ComboBoxItem With {
                        .Content = lang,
                        .Tag = lang,
                        .Foreground = New SolidColorBrush(Colors.White),
                        .Background = New SolidColorBrush(Color.FromRgb(&H2D, &H2D, &H30))
                    }
                    WinPELanguageComboBox.Items.Add(comboItem)
                Next

                ' Select en-us by default if available
                Dim defaultLangIndex = availableLanguages.IndexOf("en-us")
                If defaultLangIndex >= 0 Then
                    WinPELanguageComboBox.SelectedIndex = defaultLangIndex
                ElseIf availableLanguages.Count > 0 Then
                    WinPELanguageComboBox.SelectedIndex = 0
                End If
            Else
                ' Fallback to en-us only
                Dim comboItem As New ComboBoxItem With {
                    .Content = "en-us",
                    .Tag = "en-us",
                    .Foreground = New SolidColorBrush(Colors.White),
                    .Background = New SolidColorBrush(Color.FromRgb(&H2D, &H2D, &H30))
                }
                WinPELanguageComboBox.Items.Add(comboItem)
                WinPELanguageComboBox.SelectedIndex = 0
            End If

            WinPELanguageComboBox.Visibility = Visibility.Visible
        End If

        ' Show language label
        If WinPELanguageLabel IsNot Nothing Then
            WinPELanguageLabel.Visibility = Visibility.Visible
        End If

        ' Clear selected components list
        If Log_read_out IsNot Nothing Then
            Log_read_out.Items.Clear()
            Log_read_out.SelectionMode = SelectionMode.Single
            Log_read_out.Visibility = Visibility.Visible
        End If
    End Sub

    Private Sub ExitWinPeWizard()
        _winPeState = WinPeWizardState.Idle
        _selectedWinPeArchitecture = Nothing
        _selectedOptionalComponents.Clear()
        _selectedWinPeLanguage = "en-us" ' Reset to default
        _includeDeploymentScripts = False

        ' Hide language dropdown and label
        If WinPELanguageComboBox IsNot Nothing Then
            WinPELanguageComboBox.Visibility = Visibility.Collapsed
        End If

        If WinPELanguageLabel IsNot Nothing Then
            WinPELanguageLabel.Visibility = Visibility.Collapsed
        End If

        ShowWinPeWizardButtons(showNext:=False, showFinish:=False)
        RestoreListState()
        RestoreHiddenButtons()
        UpdateWorkspaceFolderControlsState()
    End Sub

    Private Sub ShowWinPeWizardButtons(showNext As Boolean, showFinish As Boolean)
        If WinPENextButton IsNot Nothing Then
            WinPENextButton.Visibility = If(showNext, Visibility.Visible, Visibility.Collapsed)
        End If
        If WinPEFinishButton IsNot Nothing Then
            WinPEFinishButton.Visibility = If(showFinish, Visibility.Visible, Visibility.Collapsed)
        End If
        If WinPECancelButton IsNot Nothing Then
            WinPECancelButton.Visibility = If(showNext OrElse showFinish, Visibility.Visible, Visibility.Collapsed)
        End If
    End Sub

    Private Sub BackupListState()
        If _wimListBackup Is Nothing AndAlso WimImagesListBox IsNot Nothing Then
            _wimListBackup = WimImagesListBox.Items.Cast(Of Object)().ToList()
        End If
        If _logListBackup Is Nothing AndAlso Log_read_out IsNot Nothing Then
            _logListBackup = Log_read_out.Items.Cast(Of Object)().ToList()
        End If
    End Sub

    Private Sub RestoreListState()
        If WimImagesListBox IsNot Nothing Then
            If _wimListBackup IsNot Nothing Then
                WimImagesListBox.Items.Clear()
                For Each item In _wimListBackup
                    WimImagesListBox.Items.Add(item)
                Next
                _wimListBackup = Nothing
            End If

            WimImagesListBox.SelectionMode = SelectionMode.Single
            Dim hasWimItems = WimImagesListBox.Items.Count > 0
            WimImagesListBox.Visibility = If(hasWimItems, Visibility.Visible, Visibility.Collapsed)
        End If

        If Log_read_out IsNot Nothing Then
            If _logListBackup IsNot Nothing Then
                Log_read_out.Items.Clear()
                For Each item In _logListBackup
                    Log_read_out.Items.Add(item)
                Next
                _logListBackup = Nothing
            End If

            Log_read_out.SelectionMode = SelectionMode.Single
            Dim hasLogItems = Log_read_out.Items.Count > 0
            Log_read_out.Visibility = If(hasLogItems, Visibility.Visible, Visibility.Collapsed)
        End If
    End Sub

    Private Sub HideActionButtonsForWinPe()
        If _hiddenButtonStates IsNot Nothing Then
            Return
        End If

        Dim targets As UIElement() = {
            MountActionButton, UnmountActionButton, ExportImageButton, ExportDriversButton,
            AddDriversButton, ApplyUpdatesButton, OpenMountFolderButton, SelectAllDriversButton,
            StartDriverProcessButton, CancelDriverProcessButton, SelectAllUpdatesButton,
            StartUpdateProcessButton, CancelUpdateProcessButton, DeleteEntryButton,
            _CreateWinPE, _CreateWinPE_Copy, ClearButton, CreateUsbButton, BuildWimFromSwmButton,
            WinPELanguageComboBox, WinPELanguageLabel
        }

        _hiddenButtonStates = New Dictionary(Of UIElement, Visibility)()
        For Each element In targets
            If element Is Nothing Then Continue For
            _hiddenButtonStates(element) = element.Visibility
            element.Visibility = Visibility.Collapsed
        Next
    End Sub

    Private Sub RestoreHiddenButtons()
        If _hiddenButtonStates Is Nothing Then
            Return
        End If

        For Each kvp In _hiddenButtonStates
            kvp.Key.Visibility = kvp.Value
        Next

        _hiddenButtonStates = Nothing
        UpdateActionButtonsState()
        UpdateWinPEUiState()
    End Sub

    Private Sub WimImagesListBox_MouseDoubleClick(sender As Object, e As MouseButtonEventArgs) Handles WimImagesListBox.MouseDoubleClick
        If _winPeState <> WinPeWizardState.SelectingOptionalComponents Then
            Return
        End If

        Dim selectedItem = TryCast(WimImagesListBox.SelectedItem, ListBoxItem)
        Dim componentName = TryCast(selectedItem?.Tag, String)
        If String.IsNullOrWhiteSpace(componentName) Then
            componentName = TryCast(selectedItem?.Content, String)
        End If

        If String.IsNullOrWhiteSpace(componentName) Then
            Return
        End If

        AddOptionalComponentSelection(componentName)
    End Sub

    Private Sub AddOptionalComponentSelection(componentName As String)
        If Log_read_out IsNot Nothing AndAlso Not Log_read_out.Items.Cast(Of Object)().Any(Function(item) String.Equals(TryCast(item, String), componentName, StringComparison.OrdinalIgnoreCase)) Then
            Log_read_out.Items.Add(componentName)
        End If
    End Sub

    ' Discover optional components from ADK directory
    Private Function DiscoverOptionalComponents(ocDirectory As String) As List(Of String)
        Dim components As New List(Of String)()

        If String.IsNullOrWhiteSpace(ocDirectory) OrElse Not Directory.Exists(ocDirectory) Then
            Return components
        End If

        Try
            Dim cabFiles = Directory.GetFiles(ocDirectory, "WinPE-*.cab", SearchOption.TopDirectoryOnly)

            For Each cabFile In cabFiles
                Dim fileName = Path.GetFileNameWithoutExtension(cabFile)
                ' Only add if it's a base component (not a language-specific one)
                If Not String.IsNullOrWhiteSpace(fileName) AndAlso Not fileName.Contains("_") Then
                    components.Add(fileName)
                End If
            Next

            ' Sort alphabetically for consistent UI
            components.Sort()
        Catch ex As Exception
            Debug.WriteLine($"Failed to discover optional components: {ex.Message}")
        End Try

        Return components
    End Function

    ' Discover available languages from ADK directory
    Private Function DiscoverAvailableLanguages(ocDirectory As String) As List(Of String)
        Dim languages As New List(Of String)()

        If String.IsNullOrWhiteSpace(ocDirectory) OrElse Not Directory.Exists(ocDirectory) Then
            Return languages
        End If

        Try
            Dim subdirs = Directory.GetDirectories(ocDirectory, "*", SearchOption.TopDirectoryOnly)

            For Each subdir In subdirs
                Dim dirName = Path.GetFileName(subdir)
                ' Language folders are typically named like "en-us", "ar-sa", etc. (contains hyphen)
                If Not String.IsNullOrWhiteSpace(dirName) AndAlso dirName.Contains("-") Then
                    languages.Add(dirName)
                End If
            Next

            ' Sort alphabetically, but prioritize en-us
            languages.Sort()
            If languages.Contains("en-us") Then
                languages.Remove("en-us")
                languages.Insert(0, "en-us")
            End If
        Catch ex As Exception
            Debug.WriteLine($"Failed to discover languages: {ex.Message}")
        End Try

        Return languages
    End Function

    ' Handle language selection change
    Private Sub WinPELanguageComboBox_SelectionChanged(sender As Object, e As SelectionChangedEventArgs)
        If WinPELanguageComboBox Is Nothing OrElse WinPELanguageComboBox.SelectedItem Is Nothing Then
            Return
        End If

        Dim selectedItem = TryCast(WinPELanguageComboBox.SelectedItem, ComboBoxItem)
        Dim language = TryCast(selectedItem?.Tag, String)

        If Not String.IsNullOrWhiteSpace(language) Then
            _selectedWinPeLanguage = language
        End If
    End Sub

    Private Sub UpdateWinPEStatus(message As String, Optional detail As String = "", Optional displayAsCreation As Boolean = False)
        Dim updateAction As Action = Sub()
                                         If MountSizeProgressText IsNot Nothing Then
                                             If displayAsCreation Then
                                                 MountSizeProgressText.Text = "Creating WinPE"
                                             Else
                                                 MountSizeProgressText.Text = If(String.IsNullOrWhiteSpace(message), " ", message)
                                             End If
                                             MountSizeProgressText.Visibility = Visibility.Visible
                                         End If

                                         If MountSizeProgressTextDetail IsNot Nothing Then
                                             Dim detailText As String
                                             If displayAsCreation Then
                                                 Dim combined = message
                                                 If Not String.IsNullOrWhiteSpace(detail) Then
                                                     combined = If(String.IsNullOrWhiteSpace(combined), detail, combined & Environment.NewLine & detail)
                                                 End If
                                                 detailText = combined
                                             Else
                                                 detailText = detail
                                             End If

                                             MountSizeProgressTextDetail.Text = detailText
                                             MountSizeProgressTextDetail.Visibility = If(String.IsNullOrWhiteSpace(detailText), Visibility.Collapsed, Visibility.Visible)
                                         End If
                                     End Sub

        Dim dispatcherTarget = If(MountSizeProgressText IsNot Nothing, MountSizeProgressText.Dispatcher, Me.Dispatcher)
        If dispatcherTarget Is Nothing Then
            updateAction()
            Return
        End If

        If dispatcherTarget.CheckAccess() Then
            updateAction()
        Else
            dispatcherTarget.Invoke(updateAction)
        End If
    End Sub

    Private Sub ClearWinPEStatus()
        Dim clearAction As Action = Sub()
                                        If MountSizeProgressText IsNot Nothing Then
                                            MountSizeProgressText.Text = " "
                                            MountSizeProgressText.Visibility = Visibility.Collapsed
                                        End If
                                        If MountSizeProgressTextDetail IsNot Nothing Then
                                            MountSizeProgressTextDetail.Text = ""
                                            MountSizeProgressTextDetail.Visibility = Visibility.Collapsed
                                        End If
                                    End Sub

        Dim dispatcherTarget = If(MountSizeProgressText IsNot Nothing, MountSizeProgressText.Dispatcher, Me.Dispatcher)
        If dispatcherTarget Is Nothing Then
            clearAction()
            Return
        End If

        If dispatcherTarget.CheckAccess() Then
            clearAction()
        Else
            dispatcherTarget.Invoke(clearAction)
        End If
    End Sub

    Private Sub DeleteEntryButton_Click(sender As Object, e As RoutedEventArgs)
        If Log_read_out Is Nothing OrElse Log_read_out.SelectedItems.Count = 0 Then
            Return
        End If

        Dim itemsToRemove = Log_read_out.SelectedItems.Cast(Of Object)().ToList()
        For Each item In itemsToRemove
            Log_read_out.Items.Remove(item)
            Dim componentName = TryCast(item, String)
            If componentName IsNot Nothing Then
                _selectedOptionalComponents.Remove(componentName)
            End If
        Next
    End Sub

    Private Async Function CreateWinPeImageAsync(architecture As String) As Task(Of Boolean)
        If String.IsNullOrWhiteSpace(architecture) Then
            MessageBox.Show("Select an architecture before creating WinPE.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Information)
            Return False
        End If

        Dim archToken = MapToCopypeArchitecture(architecture)
        If String.IsNullOrEmpty(archToken) Then
            MessageBox.Show($"Unsupported WinPE architecture: {architecture}", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
            Return False
        End If

        Dim optionalComponents = NormalizeWinPeOptionalComponents(_selectedOptionalComponents)
        Dim controlsLocked As Boolean = False
        Dim mountMounted As Boolean = False
        Dim shouldCommit As Boolean = False
        Dim operationSucceeded As Boolean = False
        Dim operationFailed As Boolean = False
        Dim preserveFailedMount As Boolean = False
        Dim pendingException As Exception = Nothing

        Try
            DisableAllControls()
            controlsLocked = True
            StopWinPeFolderWatcher()

            Dim copypePath = Await Task.Run(Function() LocateCopypeScript())
            If String.IsNullOrEmpty(copypePath) Then
                UpdateWinPEStatus("copype.cmd was not found. Install the Windows ADK with the WinPE add-ons and try again.", displayAsCreation:=True)
                MessageBox.Show("Unable to locate copype.cmd. Install the Windows ADK with the WinPE add-ons and try again.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
                operationFailed = True
                Return False
            End If

            Dim validationError = ValidateWinPeBuildInputs(copypePath, archToken, optionalComponents)
            If Not String.IsNullOrWhiteSpace(validationError) Then
                UpdateWinPEStatus("WinPE preflight validation failed.", validationError, displayAsCreation:=True)
                MessageBox.Show(validationError, "WinPE Preflight", MessageBoxButton.OK, MessageBoxImage.Error)
                operationFailed = True
                Return False
            End If

            UpdateWinPEStatus($"Resetting WinPE workspace ({architecture.ToUpperInvariant()})...", displayAsCreation:=True)

            Dim workspaceReady = Await PrepareWinPeWorkspaceAsync()
            If Not workspaceReady Then
                UpdateWinPEStatus("Unable to reset the WinPE workspace. Close any open files and try again.", displayAsCreation:=True)
                MessageBox.Show("Unable to reset the WinPE workspace. Close any open files under the WinPE folder and try again.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
                operationFailed = True
                Return False
            End If

            UpdateWinPEStatus("Running copype to lay down base WinPE media...", displayAsCreation:=True)

            Dim copypeDir = Path.GetDirectoryName(copypePath)
            Dim copypeCommand = $"copype.cmd {archToken} ""{WinPeRootDirectory}"""
            Dim dandISetEnvPath = LocateDandISetEnv(copypePath)
            Dim chainedCommand = $"cd /d ""{copypeDir}"" && {copypeCommand}"
            If Not String.IsNullOrEmpty(dandISetEnvPath) Then
                chainedCommand = $"call ""{dandISetEnvPath}"" && {chainedCommand}"
            End If
            Dim copypeArgs = $"/V:ON /c ""{chainedCommand}"""  ' Initialize Deployment env (if present), cd into copype folder, then run copype with delayed expansion
            Dim copypeResult As (ExitCode As Integer, StdOut As String, StdErr As String)
            StartDismIndicator()
            Try
                copypeResult = Await RunCommandAsync("cmd.exe", copypeArgs)
            Finally
                StopDismIndicator()
            End Try
            If copypeResult.ExitCode <> 0 Then
                UpdateWinPEStatus("copype failed. See the generated log for details.", displayAsCreation:=True)
                Dim detailText = GetCopypeErrorDetails(copypeCommand, copypeResult)
                MessageBox.Show(detailText, "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
                operationFailed = True
                Return False
            End If

            Dim bootWimPath = Path.Combine(WinPeRootDirectory, "media", "sources", "boot.wim")
            If Not File.Exists(bootWimPath) OrElse New FileInfo(bootWimPath).Length = 0 Then
                UpdateWinPEStatus("copype did not produce boot.wim. Verify your ADK installation.", displayAsCreation:=True)
                MessageBox.Show("copype did not produce a readable, non-empty boot.wim.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
                operationFailed = True
                Return False
            End If

            Directory.CreateDirectory(WinPeMountDirectory)
            Await RunDismSimpleAsync(" /Cleanup-Mountpoints")

            Try
                Dim mountResult = Await RunDismSimpleAsync($"/Mount-Image /ImageFile:""{bootWimPath}"" /Index:1 /MountDir:""" & WinPeMountDirectory & """")
                If mountResult.ExitCode <> 0 Then
                    mountResult = Await RetryWinPeMountAsync(bootWimPath)
                End If
                If mountResult.ExitCode <> 0 Then
                    Dim mountDetails = If(String.IsNullOrWhiteSpace(mountResult.StdErr), mountResult.StdOut, mountResult.StdErr)
                    MessageBox.Show($"Failed to mount WinPE image after cleanup and retry:{Environment.NewLine}{mountDetails}", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
                    operationFailed = True
                    Return False
                End If

                mountMounted = True
                Dim mountedSystemPath = Path.Combine(WinPeMountDirectory, "Windows", "System32")
                If Not Directory.Exists(mountedSystemPath) Then
                    UpdateWinPEStatus("The mounted image failed validation.", $"Missing: {mountedSystemPath}", displayAsCreation:=True)
                    operationFailed = True
                    Exit Try
                End If

                If optionalComponents.Count > 0 Then
                    Dim ocSummary = If(optionalComponents.Count <= 5,
                                        String.Join(", ", optionalComponents),
                                        String.Join(", ", optionalComponents.Take(5)) & $" (+{optionalComponents.Count - 5} more)")
                    UpdateWinPEStatus("Adding optional WinPE components...", $"Components: {ocSummary}", displayAsCreation:=True)
                    Dim ocRoot = GetOptionalComponentsDirectory(copypePath, archToken)
                    If String.IsNullOrEmpty(ocRoot) OrElse Not Directory.Exists(ocRoot) Then
                        UpdateWinPEStatus("Optional component folder missing.", $"Checked: {ocRoot}", displayAsCreation:=True)
                        MessageBox.Show($"Optional component folder not found for {architecture}.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
                        operationFailed = True
                        Exit Try
                    End If

                    Dim added = Await AddOptionalComponentsToWinPeAsync(ocRoot, optionalComponents)
                    If Not added Then
                        UpdateWinPEStatus("Failed to add optional components.", "Review DISM output for failing package details.", displayAsCreation:=True)
                        operationFailed = True
                        Exit Try
                    End If
                End If

                If _includeDeploymentScripts Then
                    Dim scriptsAdded = Await AddDeploymentScriptsToWinPeAsync()
                    If Not scriptsAdded Then
                        operationFailed = True
                        Exit Try
                    End If
                End If

                UpdateWinPEStatus("Finalizing WinPE image...", $"Committing changes to {WinPeRootDirectory}", displayAsCreation:=True)
                shouldCommit = True
            Catch ex As Exception
                pendingException = ex
            End Try

            If mountMounted Then
                Dim unmountSwitch = If(shouldCommit, "/Commit", "/Discard")
                Dim unmountArguments = $"/Unmount-Image /MountDir:""{WinPeMountDirectory}"" {unmountSwitch}"
                Dim unmountResult = Await RunUnmountWithLockRecoveryAsync(WinPeMountDirectory, unmountArguments)
                If unmountResult.ExitCode <> 0 Then
                    Dim unmountDetails = If(String.IsNullOrWhiteSpace(unmountResult.StdErr), unmountResult.StdOut, unmountResult.StdErr)
                    MessageBox.Show($"WinPE could not be finalized and unmounted:{Environment.NewLine}{unmountDetails}{Environment.NewLine}{Environment.NewLine}The mount has been left available for recovery.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Warning)
                    shouldCommit = False
                    operationFailed = True
                    preserveFailedMount = True
                Else
                    Await RunDismSimpleAsync("/Cleanup-Mountpoints")
                    Await Task.Delay(500)
                    If Directory.Exists(WinPeMountDirectory) AndAlso Not IsDirectoryEmpty(WinPeMountDirectory) Then
                        MessageBox.Show($"DISM reported success, but the WinPE mount folder is still in use:{Environment.NewLine}{WinPeMountDirectory}", "WinPE Finalization", MessageBoxButton.OK, MessageBoxImage.Warning)
                        operationFailed = True
                        shouldCommit = False
                    ElseIf shouldCommit Then
                        operationSucceeded = True
                    End If
                End If
            End If

            If pendingException IsNot Nothing Then
                Throw pendingException
            End If

            If Not shouldCommit OrElse Not operationSucceeded OrElse operationFailed Then
                If Not preserveFailedMount Then
                    Try
                        Debug.WriteLine("WinPE creation failed - performing mount cleanup")
                        If Directory.Exists(WinPeMountDirectory) AndAlso Not IsDirectoryEmpty(WinPeMountDirectory) Then
                            Debug.WriteLine($"Forcing unmount of {WinPeMountDirectory}")
                            Dim unmountArguments = $"/Unmount-Image /MountDir:""{WinPeMountDirectory}"" /Discard"
                            Await RunUnmountWithLockRecoveryAsync(WinPeMountDirectory, unmountArguments)
                        End If
                        Await RunDismSimpleAsync(" /Cleanup-Mountpoints")
                    Catch ex As Exception
                        Debug.WriteLine($"WinPE mount cleanup failed (non-fatal): {ex.Message}")
                    End Try
                End If

                Return False
            End If

            Dim manifest As New LabPeManifestInfo With {
                .Architecture = architecture,
                .GeneratedOn = DateTime.UtcNow,
                .OptionalComponents = New List(Of String)(optionalComponents),
                .IncludesDeploymentScripts = _includeDeploymentScripts
            }

            If Not PersistLabPeManifest(manifest) Then
                MessageBox.Show($"WinPE was created, but its manifest could not be saved:{Environment.NewLine}{ManifestFilePath}", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
                operationFailed = True
                Return False
            End If
            UpdateWinPEStatus("WinPE image finalized.", $"Manifest updated at {ManifestFilePath}", displayAsCreation:=True)
            _labPeManifest = manifest
            UpdateWinPEUiState()

            Return True
        Finally
            ' ✅ ROBUST ERROR RECOVERY: Reset UI to launch state if operation failed
            If Not operationSucceeded OrElse operationFailed Then
                Debug.WriteLine("WinPE creation failed - resetting UI to launch state")
                ExitWinPeWizard()
            End If

            StartWinPeFolderWatcher()
            If controlsLocked Then
                EnableAllControls()
            End If
            ClearWinPEStatus()
        End Try
    End Function

    Private Async Function AddDeploymentScriptsToWinPeAsync() As Task(Of Boolean)
        Dim extractionDirectory = Path.Combine(Path.GetTempPath(), $"DISMLab-Scripts-{Guid.NewGuid():N}")
        Dim requiredFiles As String() = {
            "Apply-Image.bat",
            "ApplyRecovery.bat",
            "Capture-Image.cmd",
            "startnet.cmd",
            "WinPEMenu.cmd"
        }

        Try
            UpdateWinPEStatus("Adding deployment scripts...", "Embedding the toolkit in X:\Scripts", displayAsCreation:=True)
            Await Task.Run(Sub() ExtractDeploymentScripts(extractionDirectory))

            Dim missingFiles = requiredFiles.Where(Function(fileName) Not File.Exists(Path.Combine(extractionDirectory, fileName))).ToList()
            If missingFiles.Count > 0 Then
                Throw New InvalidDataException("Embedded deployment toolkit is missing: " & String.Join(", ", missingFiles))
            End If

            Dim targetDirectory = Path.Combine(WinPeMountDirectory, "Scripts")
            Await Task.Run(Sub() CopyDirectoryTree(extractionDirectory, targetDirectory))

            Dim systemStartnetPath = Path.Combine(WinPeMountDirectory, "Windows", "System32", "startnet.cmd")
            File.Copy(Path.Combine(extractionDirectory, "startnet.cmd"), systemStartnetPath, True)
            Return True
        Catch ex As Exception
            UpdateWinPEStatus("Failed to add deployment scripts.", ex.Message, displayAsCreation:=True)
            MessageBox.Show($"Unable to add the deployment scripts to WinPE:{Environment.NewLine}{ex.Message}", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
            Return False
        Finally
            Try
                If Directory.Exists(extractionDirectory) Then
                    Directory.Delete(extractionDirectory, True)
                End If
            Catch ex As Exception
                Debug.WriteLine("Unable to clean up extracted deployment scripts: " & ex.Message)
            End Try
        End Try
    End Function

    Private Shared Sub ExtractDeploymentScripts(destinationDirectory As String)
        Const resourcePrefix As String = "DISM_Lab."
        Dim assembly = GetType(MainWindow).Assembly
        Dim resourceNames = assembly.GetManifestResourceNames().Where(Function(name) name.StartsWith(resourcePrefix, StringComparison.Ordinal)).ToList()
        If resourceNames.Count = 0 Then
            Throw New InvalidDataException("No embedded deployment scripts were found.")
        End If

        Directory.CreateDirectory(destinationDirectory)
        For Each resourceName In resourceNames
            Dim fileName = resourceName.Substring(resourcePrefix.Length)
            Dim destinationPath = Path.Combine(destinationDirectory, fileName)
            Using source = assembly.GetManifestResourceStream(resourceName)
                If source Is Nothing Then
                    Throw New InvalidDataException("Unable to read embedded resource: " & resourceName)
                End If
                Using destination = File.Create(destinationPath)
                    source.CopyTo(destination)
                End Using
            End Using
        Next
    End Sub

    ' ==================== ENHANCED: APPLY UPDATES FUNCTIONALITY WITH SELECTION UI ====================

    Private Async Sub ApplyUpdatesButton_Click(sender As Object, e As RoutedEventArgs)
        If Not ValidateSingleSelection("apply updates") Then
            Return
        End If

        DisableAllControls()

        Try
            Await ApplyUpdatesAsync()
        Finally
            EnableAllControls()
            RestoreMountButtonState()
        End Try
    End Sub

    Private Async Function ApplyUpdatesAsync() As Task
        If Not IsAdministrator() Then
            MessageBox.Show("Administrator privileges required.", "DISM", MessageBoxButton.OK, MessageBoxImage.Warning)
            Return
        End If

        Dim idx As Integer
        If Not TryGetSelectedIndex(idx) Then
            MessageBox.Show("Could not parse selected index.", "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End If

        ' Show folder dialog for updates source
        Dim folderDialog As New WinForms.FolderBrowserDialog() With {
            .Description = "Select folder containing updates (.msu/.cab files)",
            .ShowNewFolderButton = True
        }

        If folderDialog.ShowDialog() <> WinForms.DialogResult.OK Then
            Return
        End If

        Dim updatesSourcePath = folderDialog.SelectedPath

        If String.IsNullOrWhiteSpace(updatesSourcePath) OrElse Not Directory.Exists(updatesSourcePath) Then
            MessageBox.Show("Invalid updates source path selected.", "Error", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End If

        ' Scan for .msu and .cab files in folder and subfolders
        Dim updateFiles As New List(Of String)

        Try
            Dim msuFiles = Await Task.Run(Function() Directory.GetFiles(updatesSourcePath, "*.msu", SearchOption.AllDirectories))
            Dim cabFiles = Await Task.Run(Function() Directory.GetFiles(updatesSourcePath, "*.cab", SearchOption.AllDirectories))

            updateFiles.AddRange(msuFiles)
            updateFiles.AddRange(cabFiles)
        Catch ex As Exception
            MessageBox.Show($"Failed to scan for update files:{Environment.NewLine}{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End Try

        If updateFiles.Count = 0 Then
            MessageBox.Show("No .msu or .cab update files found in the selected folder.", "DISM", MessageBoxButton.OK, MessageBoxImage.Information)
            Return
        End If

        ' Show selection UI and wait for user to select files
        Dim selectedUpdates = Await ShowUpdateSelectionUIAsync(updateFiles.ToArray())

        If selectedUpdates Is Nothing OrElse selectedUpdates.Count = 0 Then
            ' User cancelled or selected nothing
            Return
        End If

        ' Check if we need to mount the image
        Dim hadExistingMount = _isMounted
        Dim needsMount = Not hadExistingMount
        Dim mountPath As String = Nothing
        If Not EnsureMountDirectory(mountPath) Then
            Return
        End If

        Dim updatesApplied As Boolean = False
        Try
            DisableMountControls()

            ' Mount image if not already mounted
            If needsMount Then
                If Not Await MountImageForOperationAsync(mountPath, idx, False) Then
                    MessageBox.Show("Failed to mount image. Apply updates cancelled.", "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
                    UpdateMountDirState()
                    Return
                End If
            End If

            ' Apply selected updates
            Await ApplyUpdatesToMountAsync(mountPath, selectedUpdates.ToArray())
            updatesApplied = True

            ' Load and display log file while the image is still mounted
            Await LoadAndDisplayLogFileAsync(mountPath)

            ' Unmount if we mounted it
            If needsMount Then
                Await UnmountAfterOperationAsync(mountPath, True)
            End If

        Catch ex As Exception
            MessageBox.Show($"Error during update application:{Environment.NewLine}{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error)
            ResetMountProgressUi()
        Finally
            UpdateMountDirState()
        End Try

        If updatesApplied AndAlso hadExistingMount AndAlso _isMounted Then
            Await PromptMountedImageDismountAsync(mountPath)
        End If
    End Function

    ' Show update selection UI with Select All, Start, Cancel buttons
    Private Async Function ShowUpdateSelectionUIAsync(updateFiles As String()) As Task(Of List(Of String))
        Return Await Task.Run(Function()
                                  Dim selectedFiles As List(Of String) = Nothing

                                  Dispatcher.Invoke(Sub()
                                                        ' Populate listbox with update filenames
                                                        Log_read_out.Items.Clear()

                                                        For Each updateFile In updateFiles
                                                            Dim fileName = Path.GetFileName(updateFile)
                                                            Dim item As New ListBoxItem With {
                                                                .Content = fileName,
                                                                .Tag = updateFile
                                                            }
                                                            Log_read_out.Items.Add(item)
                                                        Next

                                                        ' Enable multiple selection
                                                        Log_read_out.SelectionMode = SelectionMode.Multiple
                                                        Log_read_out.Visibility = Visibility.Visible
                                                        _updateSelectionMode = True

                                                        ' Show Select All, Start, Cancel buttons
                                                        ShowUpdateSelectionControls(True)
                                                    End Sub)

                                  ' Wait for user to make selection
                                  While _updateSelectionMode
                                      Thread.Sleep(SelectionModeSpinDelayMs)
                                  End While

                                  ' Return selected files
                                  Dispatcher.Invoke(Sub()
                                                        selectedFiles = New List(Of String)(_selectedUpdateFiles)
                                                        _selectedUpdateFiles.Clear()

                                                        ' Hide selection UI
                                                        Log_read_out.Visibility = Visibility.Collapsed
                                                        ShowUpdateSelectionControls(False)
                                                    End Sub)

                                  Return selectedFiles
                              End Function)
    End Function

    ' Show/hide update selection control buttons
    Private Sub ShowUpdateSelectionControls(show As Boolean)
        If show Then
            If SelectAllUpdatesButton IsNot Nothing Then
                SelectAllUpdatesButton.Visibility = Visibility.Visible
                SelectAllUpdatesButton.IsEnabled = True
            End If

            If StartUpdateProcessButton IsNot Nothing Then
                StartUpdateProcessButton.Visibility = Visibility.Visible
                StartUpdateProcessButton.IsEnabled = True
            End If

            If CancelUpdateProcessButton IsNot Nothing Then
                CancelUpdateProcessButton.Visibility = Visibility.Visible
                CancelUpdateProcessButton.IsEnabled = True
            End If
        Else
            If SelectAllUpdatesButton IsNot Nothing Then
                SelectAllUpdatesButton.Visibility = Visibility.Collapsed
            End If

            If StartUpdateProcessButton IsNot Nothing Then
                StartUpdateProcessButton.Visibility = Visibility.Collapsed
            End If

            If CancelUpdateProcessButton IsNot Nothing Then
                CancelUpdateProcessButton.Visibility = Visibility.Collapsed
            End If
        End If
    End Sub

    ' Select All button click handler for updates
    Private Sub SelectAllUpdatesButton_Click(sender As Object, e As RoutedEventArgs)
        If Log_read_out IsNot Nothing Then
            Log_read_out.SelectAll()
        End If
    End Sub

    ' Start update process button click handler
    Private Sub StartUpdateProcessButton_Click(sender As Object, e As RoutedEventArgs)
        If Log_read_out IsNot Nothing AndAlso Log_read_out.SelectedItems.Count > 0 Then
            ' Collect selected files
            _selectedUpdateFiles.Clear()
            For Each item As ListBoxItem In Log_read_out.SelectedItems
                If item.Tag IsNot Nothing Then
                    _selectedUpdateFiles.Add(item.Tag.ToString())
                End If
            Next

            ' Exit selection mode
            _updateSelectionMode = False
        Else
            MessageBox.Show("Please select at least one update file.", "No Selection", MessageBoxButton.OK, MessageBoxImage.Information)
        End If
    End Sub

    ' Cancel update process button click handler
    Private Sub CancelUpdateProcessButton_Click(sender As Object, e As RoutedEventArgs)
        _selectedUpdateFiles.Clear()
        _updateSelectionMode = False
    End Sub

    ' ==================== APPLY UPDATES TO MOUNT ====================

    ' Apply selected updates to mounted image
    Private Async Function ApplyUpdatesToMountAsync(mountPath As String, updateFiles As String()) As Task
        If updateFiles Is Nothing OrElse updateFiles.Length = 0 Then
            Return
        End If

        Dim logPath = GetLogFilePath(mountPath)
        Dim timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")

        ' Write log header
        WriteToLog(logPath, "")
        WriteToLog(logPath, $"========== Apply Updates Operation - {timestamp} ==========")

        Dim totalUpdates = updateFiles.Length
        Dim processedCount = 0

        For Each updateFile In updateFiles
            processedCount += 1
            Dim updateName = Path.GetFileName(updateFile)

            ' Update progress UI
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Text = $"{processedCount}/{totalUpdates}"
            End If

            If MountSizeProgressTextDetail IsNot Nothing Then
                MountSizeProgressTextDetail.Text = $"Applying: {updateName}"
            End If

            ' Make progress visible
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Visibility = Visibility.Visible
            End If
            If MountSizeProgressTextDetail IsNot Nothing Then
                MountSizeProgressTextDetail.Visibility = Visibility.Visible
            End If

            ' Apply update using DISM
            Dim args = $"/Image:""" & mountPath & """ /Add-Package /PackagePath:""" & updateFile & """"
            Dim result = Await RunDismSimpleAsync(args)

            ' Log result
            Dim status = If(result.ExitCode = 0, "SUCCESS", $"FAILED (Code: {result.ExitCode})")
            Dim logEntry = $"[{timestamp}] UPDATE: {updateName} - {status}"
            WriteToLog(logPath, logEntry)

            ' Small delay to show each update being processed
            Await Task.Delay(SelectionModeSpinDelayMs)
        Next

        WriteToLog(logPath, $"========== Total Updates Processed: {totalUpdates} ==========")
        WriteToLog(logPath, "")

        ' Show completion
        If MountSizeProgressText IsNot Nothing Then
            MountSizeProgressText.Text = "Complete"
            MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
        End If

        If MountSizeProgressTextDetail IsNot Nothing Then
            MountSizeProgressTextDetail.Text = $"{totalUpdates} update(s) processed"
        End If

        Await Task.Delay(SuccessDisplayDelayMs)

        ' Reset text color
        If MountSizeProgressText IsNot Nothing Then
            MountSizeProgressText.Foreground = New SolidColorBrush(Color.FromRgb(&HCC, &HCC, &HCC))
        End If

        ResetMountProgressUi()
    End Function

    ' ==================== SUPPORT HELPERS ====================

    Private Sub EnableDarkTitleBar()
        Try
            Dim hwnd = New WindowInteropHelper(Me).Handle
            If hwnd = IntPtr.Zero Then Return

            Dim useDark As Integer = 1
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, useDark, Marshal.SizeOf(Of Integer)())
        Catch ex As Exception
            Debug.WriteLine("Failed to enable dark title bar: " & ex.Message)
        End Try
    End Sub

    Private Async Function CheckAndDismountMountedImagesAsync() As Task
        Try
            Await RunDismSimpleAsync(" /Cleanup-Mountpoints")
        Catch ex As Exception
            Debug.WriteLine("Cleanup mountpoints failed: " & ex.Message)
        Finally
            UpdateMountDirState()
        End Try
    End Function

    Private Sub DisableMountControls()
        If SelectWimButton IsNot Nothing Then SelectWimButton.IsEnabled = False
        If OpenMountFolderButton IsNot Nothing Then OpenMountFolderButton.IsEnabled = False
    End Sub

    Private Sub UpdateMountDirState()
        Dim controlsLocked = _operationInProgress

        If SelectWimButton IsNot Nothing Then
            SelectWimButton.IsEnabled = Not controlsLocked
        End If

        UpdateOpenMountFolderButtonState()
        UpdateWorkspaceFolderControlsState()
    End Sub

    Private Async Function MountImageForOperationAsync(mountPath As String, index As Integer, isReadOnlyMount As Boolean) As Task(Of Boolean)
        If _isMounted Then
            Return True
        End If

        If String.IsNullOrWhiteSpace(_wimPath) Then
            MessageBox.Show("Select an image before continuing.", "DISM", MessageBoxButton.OK, MessageBoxImage.Information)
            Return False
        End If

        Try
            Directory.CreateDirectory(mountPath)
        Catch ex As Exception
            MessageBox.Show("Unable to prepare the mount directory: " & ex.Message, "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
            Return False
        End Try

        Dim args = String.Format("/Mount-Image /ImageFile:""{0}"" /Index:{1} /MountDir:""{2}""", _wimPath, index, mountPath)
        If isReadOnlyMount Then
            args &= " /ReadOnly"
        End If

        ShowMountDebugInfo(args)

        Dim result = Await RunDismSimpleAsync(args)
        If result.ExitCode = 0 Then
            _isMounted = True
            UpdateWindowTitle()
            UpdateMountUi()
            Return True
        End If

        MessageBox.Show("Mount failed (code " & result.ExitCode & "):" & Environment.NewLine & result.StdErr, "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
        Return False
    End Function

    Private Function GetLogFilePath(mountPath As String) As String
        If String.IsNullOrWhiteSpace(mountPath) OrElse Not Directory.Exists(mountPath) Then
            Return Nothing
        End If

        Dim logFolder As String
        Try
            logFolder = Path.Combine(mountPath, ImageLogRelativeFolder)
            Directory.CreateDirectory(logFolder)
        Catch ex As Exception
            Debug.WriteLine("Unable to prepare image log folder: " & ex.Message)
            Return Nothing
        End Try

        Return Path.Combine(logFolder, ImageLogFileName)
    End Function

    Private Sub WriteToLog(path As String, message As String)
        If String.IsNullOrEmpty(path) Then
            Return
        End If

        Try
            Dim directoryPath = System.IO.Path.GetDirectoryName(path)
            If Not String.IsNullOrEmpty(directoryPath) Then
                Directory.CreateDirectory(directoryPath)
            End If

            SyncLock _logSyncRoot
                File.AppendAllText(path, message & Environment.NewLine)
            End SyncLock
        Catch ex As Exception
            Debug.WriteLine("Failed to write to log: " & ex.Message)
        End Try
    End Sub

    Private Sub EnsureWinPeDirectories()
        Directory.CreateDirectory(AppStorageRoot)
        Directory.CreateDirectory(WinPeRootDirectory)
        Directory.CreateDirectory(WinPeMountDirectory)
        Directory.CreateDirectory(LogsDirectory)
    End Sub

    Private Function GetCopypeErrorDetails(command As String, result As (ExitCode As Integer, StdOut As String, StdErr As String)) As String
        Dim primaryOutput = If(Not String.IsNullOrWhiteSpace(result.StdErr), result.StdErr.Trim(), result.StdOut.Trim())
        Dim sb As New StringBuilder()
        sb.AppendLine($"copype failed with exit code {result.ExitCode}.")
        If Not String.IsNullOrWhiteSpace(primaryOutput) Then
            sb.AppendLine(primaryOutput)
        Else
            sb.AppendLine("copype did not produce additional output.")
        End If

        Dim logPath As String = Nothing
        Try
            Directory.CreateDirectory(LogsDirectory)
            logPath = Path.Combine(LogsDirectory, $"copype-error-{DateTime.UtcNow:yyyyMMddHHmmss}.log")
            Dim logBuilder As New StringBuilder()
            logBuilder.AppendLine($"Command: {command}")
            logBuilder.AppendLine($"Exit Code: {result.ExitCode}")
            logBuilder.AppendLine("STDOUT:")
            logBuilder.AppendLine(result.StdOut)
            logBuilder.AppendLine("STDERR:")
            logBuilder.AppendLine(result.StdErr)
            File.WriteAllText(logPath, logBuilder.ToString())
        Catch ex As Exception
            logPath = Nothing
            Debug.WriteLine("Failed to write copype log: " & ex.Message)
        End Try

        If Not String.IsNullOrEmpty(logPath) Then
            sb.AppendLine($"Details were saved to: {logPath}")
        End If

        Return sb.ToString().Trim()
    End Function

    Private Function PersistLabPeManifest(manifest As LabPeManifestInfo) As Boolean
        If manifest Is Nothing Then
            Return False
        End If

        EnsureWinPeDirectories()

        Try
            Dim options As New JsonSerializerOptions With {.WriteIndented = True}
            Dim json = JsonSerializer.Serialize(manifest, options)
            File.WriteAllText(ManifestFilePath, json)
            Return True
        Catch ex As Exception
            Debug.WriteLine("Unable to persist WinPE manifest: " & ex.Message)
            Return False
        End Try
    End Function

    Private Sub RefreshLabPeManifest()
        If Not File.Exists(ManifestFilePath) Then
            _labPeManifest = Nothing
            _lastManifestExists = False
            _lastManifestFileStamp = Nothing
            UpdateWinPEUiState()
            Return
        End If

        Try
            Dim json = File.ReadAllText(ManifestFilePath)
            _labPeManifest = JsonSerializer.Deserialize(Of LabPeManifestInfo)(json)
            _lastManifestExists = True
            _lastManifestFileStamp = File.GetLastWriteTimeUtc(ManifestFilePath)
        Catch ex As Exception
            _labPeManifest = Nothing
            _lastManifestExists = False
            _lastManifestFileStamp = Nothing
            Debug.WriteLine("Failed to load WinPE manifest: " & ex.Message)
        End Try

        UpdateWinPEUiState()
    End Sub

    Private Sub StartWinPeFolderWatcher()
        Try
            StopWinPeFolderWatcher()

            Dim manifestDir = Path.GetDirectoryName(ManifestFilePath)
            Dim manifestName = Path.GetFileName(ManifestFilePath)
            If String.IsNullOrEmpty(manifestDir) OrElse String.IsNullOrEmpty(manifestName) Then
                Return
            End If

            Directory.CreateDirectory(manifestDir)

            _winPeWatcher = New FileSystemWatcher(manifestDir) With {
                .Filter = manifestName,
                .NotifyFilter = NotifyFilters.FileName Or NotifyFilters.LastWrite Or NotifyFilters.CreationTime,
                .IncludeSubdirectories = False,
                .EnableRaisingEvents = True
            }

            AddHandler _winPeWatcher.Changed, AddressOf WinPeManifestWatcherChanged
            AddHandler _winPeWatcher.Created, AddressOf WinPeManifestWatcherChanged
            AddHandler _winPeWatcher.Deleted, AddressOf WinPeManifestWatcherChanged
            AddHandler _winPeWatcher.Renamed, AddressOf WinPeManifestWatcherRenamed

            EnsureWinPeManifestPolling()
            CheckWinPeManifestState()
        Catch ex As Exception
            Debug.WriteLine("Failed to start WinPE watcher: " & ex.Message)
        End Try
    End Sub

    Private Sub StopWinPeFolderWatcher()
        If _winPeWatcher Is Nothing Then
            Return
        End If

        Try
            RemoveHandler _winPeWatcher.Changed, AddressOf WinPeManifestWatcherChanged
            RemoveHandler _winPeWatcher.Created, AddressOf WinPeManifestWatcherChanged
            RemoveHandler _winPeWatcher.Deleted, AddressOf WinPeManifestWatcherChanged
            RemoveHandler _winPeWatcher.Renamed, AddressOf WinPeManifestWatcherRenamed
        Catch
        End Try

        _winPeWatcher.Dispose()
        _winPeWatcher = Nothing
        StopWinPeManifestPolling()
    End Sub

    ' Start watching the WinPE mount directory for content changes
    Private Sub StartWinPEMountDirWatcher()
        Try
            StopWinPEMountDirWatcher()

            ' Check initial state
            CheckWinPEMountDirState()

            ' Create directory if it doesn't exist
            If Not Directory.Exists(WinPeMountDirectory) Then
                Try
                    Directory.CreateDirectory(WinPeMountDirectory)
                Catch ex As Exception
                    Debug.WriteLine($"Failed to create WinPE mount directory: {ex.Message}")
                    Return
                End Try
            End If

            _winPeMountDirWatcher = New FileSystemWatcher(WinPeMountDirectory) With {
                .NotifyFilter = NotifyFilters.FileName Or NotifyFilters.DirectoryName Or NotifyFilters.LastWrite Or NotifyFilters.Size,
                .IncludeSubdirectories = True,
                .EnableRaisingEvents = True
            }

            AddHandler _winPeMountDirWatcher.Changed, AddressOf WinPEMountDirChanged
            AddHandler _winPeMountDirWatcher.Created, AddressOf WinPEMountDirChanged
            AddHandler _winPeMountDirWatcher.Deleted, AddressOf WinPEMountDirChanged
            AddHandler _winPeMountDirWatcher.Renamed, AddressOf WinPEMountDirRenamed

            Debug.WriteLine($"Started WinPE mount directory watcher: {WinPeMountDirectory}")
        Catch ex As Exception
            Debug.WriteLine($"Failed to start WinPE mount directory watcher: {ex.Message}")
        End Try
    End Sub

    ' Stop watching the WinPE mount directory
    Private Sub StopWinPEMountDirWatcher()
        If _winPeMountDirWatcher Is Nothing Then
            Return
        End If

        Try
            RemoveHandler _winPeMountDirWatcher.Changed, AddressOf WinPEMountDirChanged
            RemoveHandler _winPeMountDirWatcher.Created, AddressOf WinPEMountDirChanged
            RemoveHandler _winPeMountDirWatcher.Deleted, AddressOf WinPEMountDirChanged
            RemoveHandler _winPeMountDirWatcher.Renamed, AddressOf WinPEMountDirRenamed
        Catch
        End Try

        _winPeMountDirWatcher.Dispose()
        _winPeMountDirWatcher = Nothing
        Debug.WriteLine("Stopped WinPE mount directory watcher")
    End Sub

    ' Handle WinPE mount directory changes
    Private Sub WinPEMountDirChanged(sender As Object, e As FileSystemEventArgs)
        ' Debounce - check state on UI thread
        Dispatcher.InvokeAsync(Sub()
                                   CheckWinPEMountDirState()
                               End Sub, DispatcherPriority.Background)
    End Sub

    ' Handle WinPE mount directory renames
    Private Sub WinPEMountDirRenamed(sender As Object, e As RenamedEventArgs)
        ' Debounce - check state on UI thread
        Dispatcher.InvokeAsync(Sub()
                                   CheckWinPEMountDirState()
                               End Sub, DispatcherPriority.Background)
    End Sub

    ' Check if WinPE mount directory is empty
    Private Sub CheckWinPEMountDirState()
        Try
            Dim wasEmpty = _isWinPeMountDirEmpty
            _isWinPeMountDirEmpty = IsDirectoryEmpty(WinPeMountDirectory)

            ' Only update UI if state changed
            If wasEmpty <> _isWinPeMountDirEmpty Then
                Debug.WriteLine($"WinPE mount directory state changed: Empty={_isWinPeMountDirEmpty}")
                UpdateWinPEUiState()
            End If
        Catch ex As Exception
            Debug.WriteLine($"Error checking WinPE mount directory state: {ex.Message}")
        End Try
    End Sub

    Private Sub WinPeManifestWatcherChanged(sender As Object, e As FileSystemEventArgs)
        HandleWinPeManifestEvent()
    End Sub

    Private Sub WinPeManifestWatcherRenamed(sender As Object, e As RenamedEventArgs)
        HandleWinPeManifestEvent()
    End Sub

    Private Sub HandleWinPeManifestEvent()
        Dispatcher.InvokeAsync(Sub()
                                   CheckWinPeManifestState()
                               End Sub, DispatcherPriority.Background)
    End Sub

    Private Sub EnsureWinPeManifestPolling()
        If _winPeManifestPollTimer Is Nothing Then
            _winPeManifestPollTimer = New DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, AddressOf WinPeManifestPollTick, Dispatcher.CurrentDispatcher)
        End If

        If Not _winPeManifestPollTimer.IsEnabled Then
            _winPeManifestPollTimer.Start()
        End If
    End Sub

    Private Sub StopWinPeManifestPolling()
        If _winPeManifestPollTimer IsNot Nothing Then
            _winPeManifestPollTimer.Stop()
        End If
    End Sub

    Private Sub WinPeManifestPollTick(sender As Object, e As EventArgs)
        CheckWinPeManifestState()
    End Sub

    Private Sub CheckWinPeManifestState()
        Try
            Dim manifestExists = File.Exists(ManifestFilePath)

            If Not manifestExists Then
                If _lastManifestExists OrElse _labPeManifest IsNot Nothing Then
                    _lastManifestExists = False
                    _lastManifestFileStamp = Nothing
                    _labPeManifest = Nothing
                    UpdateWinPEUiState()
                    UpdateWinPEStatus("WinPE manifest removed.", "Use Create WinPE to generate a new image.")
                End If
                Return
            End If

            Dim lastWrite = File.GetLastWriteTimeUtc(ManifestFilePath)
            If Not _lastManifestExists OrElse Not _lastManifestFileStamp.HasValue OrElse lastWrite > _lastManifestFileStamp.Value Then
                RefreshLabPeManifest()
                _lastManifestExists = True
                _lastManifestFileStamp = lastWrite
            End If
        Catch ex As Exception
            Debug.WriteLine("WinPE manifest poll failed: " & ex.Message)
        End Try
    End Sub

    Private Async Sub CreateUsbButton_Click(sender As Object, e As RoutedEventArgs)
        If _operationInProgress Then
            MessageBox.Show("Finish the current operation before creating bootable media.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Information)
            Return
        End If

        Dim disks As List(Of DiskInfo)
        Try
            disks = Await Task.Run(Function() EnumerateEligibleDisks())
        Catch ex As Exception
            MessageBox.Show("Unable to enumerate target disks safely: " & ex.Message, "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End Try

        If disks.Count = 0 Then
            MessageBox.Show("No eligible target disks were detected. The Windows OS disk is excluded.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Information)
            Return
        End If

        Dim selector = New DiskSelectionWindow(disks, Function() EnumerateEligibleDisks()) With {
            .Owner = Me
        }

        Dim dialogResult = selector.ShowDialog()
        If dialogResult.HasValue AndAlso dialogResult.Value AndAlso selector.SelectedDisk IsNot Nothing Then
            Dim disk = selector.SelectedDisk
            Await CreateUsbMediaAsync(disk)
        End If
    End Sub

    Private Function EnumerateEligibleDisks() As List(Of DiskInfo)
        Dim disks As New List(Of DiskInfo)()
        Dim osDiskNumbers = GetOperatingSystemDiskNumbers()

        Using searcher As New ManagementObjectSearcher("SELECT DeviceID, Index, Model, Size, MediaType, InterfaceType FROM Win32_DiskDrive")
            For Each drive As ManagementObject In searcher.Get()
                Dim indexValue As Integer
                If Not Integer.TryParse(Convert.ToString(drive("Index")), indexValue) OrElse osDiskNumbers.Contains(indexValue) Then
                    Continue For
                End If

                Dim sizeValue As Long
                Long.TryParse(Convert.ToString(drive("Size")), sizeValue)

                Dim interfaceType = Convert.ToString(drive("InterfaceType"))
                Dim disk = New DiskInfo With {
                    .Number = indexValue,
                    .Model = Convert.ToString(drive("Model")),
                    .SizeBytes = sizeValue,
                    .MediaType = Convert.ToString(drive("MediaType")),
                    .Connection = If(String.IsNullOrWhiteSpace(interfaceType), "Unknown", interfaceType),
                    .DeviceId = Convert.ToString(drive("DeviceID")),
                    .IsUsb = String.Equals(interfaceType, "USB", StringComparison.OrdinalIgnoreCase),
                    .DisplaySize = FormatBytes(sizeValue)
                }

                disks.Add(disk)
            Next
        End Using

        Return disks
    End Function

    Private Function GetOperatingSystemDiskNumbers() As HashSet(Of Integer)
        Dim windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows)
        Dim systemDrive = Path.GetPathRoot(windowsDirectory)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        If String.IsNullOrWhiteSpace(systemDrive) Then
            Throw New InvalidOperationException("Unable to determine the Windows system drive.")
        End If

        Dim diskNumbers As New HashSet(Of Integer)()
        Dim escapedDrive = systemDrive.Replace("'", "''")
        Dim query = $"ASSOCIATORS OF {{Win32_LogicalDisk.DeviceID='{escapedDrive}'}} WHERE AssocClass=Win32_LogicalDiskToPartition"

        Using searcher As New ManagementObjectSearcher(query)
            For Each partition As ManagementObject In searcher.Get()
                Dim diskIndex As Integer
                If Integer.TryParse(Convert.ToString(partition("DiskIndex")), diskIndex) Then
                    diskNumbers.Add(diskIndex)
                End If
            Next
        End Using

        If diskNumbers.Count = 0 Then
            Throw New InvalidOperationException($"Unable to identify the physical disk containing {systemDrive}.")
        End If

        Return diskNumbers
    End Function

    Private Async Function CreateUsbMediaAsync(selectedDisk As DiskInfo) As Task
        If selectedDisk Is Nothing Then
            Return
        End If

        If selectedDisk.Number < 0 Then
            MessageBox.Show("Unable to determine the selected disk number.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End If

        If Not Directory.Exists(WinPeMediaDirectory) Then
            MessageBox.Show("WinPE media was not found. Create WinPE before preparing USB media.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Warning)
            Return
        End If

        Dim prompt = $"Disk #{selectedDisk.Number}: {selectedDisk.Model}{Environment.NewLine}Size: {selectedDisk.DisplaySize}{Environment.NewLine}Connection: {selectedDisk.Connection}{Environment.NewLine}{Environment.NewLine}All data on this disk will be deleted. Continue?"
        Dim confirm = MessageBox.Show(prompt, "Prepare Target Disk", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
        If confirm <> MessageBoxResult.Yes Then
            Return
        End If

        Dim currentDisk As DiskInfo
        Try
            Dim eligibleDisks = Await Task.Run(Function() EnumerateEligibleDisks())
            currentDisk = eligibleDisks.FirstOrDefault(Function(d) d.Number = selectedDisk.Number AndAlso
                                                                    String.Equals(d.DeviceId, selectedDisk.DeviceId, StringComparison.OrdinalIgnoreCase) AndAlso
                                                                    d.SizeBytes = selectedDisk.SizeBytes AndAlso
                                                                    String.Equals(d.Model, selectedDisk.Model, StringComparison.OrdinalIgnoreCase))
        Catch ex As Exception
            MessageBox.Show("Unable to verify that the selected disk is safe to use: " & ex.Message, "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End Try

        If currentDisk Is Nothing Then
            MessageBox.Show("The selected disk is no longer available or is not eligible. Refresh the disk list and try again.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Warning)
            Return
        End If

        selectedDisk = currentDisk
        Dim bootVolumeLabel = GetBootVolumeLabelForCurrentBuild()

        DisableAllControls()
        StartDismIndicator()
        Try
            UpdateWinPEStatus("Preparing USB disk...", $"Disk #{selectedDisk.Number} ({selectedDisk.DisplaySize})", displayAsCreation:=True)

            Dim prepared = Await PrepareUsbDiskAsync(selectedDisk, WinPeBootDriveLetter, WinPeDataDriveLetter, bootVolumeLabel, WinPeDataVolumeLabel)
            If Not prepared Then
                Return
            End If

            Dim bootReady = Await WaitForDriveReadyAsync(WinPeBootDriveLetter, TimeSpan.FromSeconds(30))
            Dim dataReady = Await WaitForDriveReadyAsync(WinPeDataDriveLetter, TimeSpan.FromSeconds(30))
            If Not (bootReady AndAlso dataReady) Then
                MessageBox.Show("Windows did not expose the WinPE partitions (P: and I:) after disk preparation.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
                Return
            End If

            Dim bootRoot = String.Format("{0}:\", Char.ToUpperInvariant(WinPeBootDriveLetter))
            Dim dataRoot = String.Format("{0}:\", Char.ToUpperInvariant(WinPeDataDriveLetter))
            UpdateWinPEStatus("Copying WinPE media...", $"Boot partition {bootRoot}", displayAsCreation:=True)
            Await CopyWinPeMediaAsync(bootRoot)

            Try
                Directory.CreateDirectory(Path.Combine(dataRoot, WinPeDataVolumeLabel))
            Catch
            End Try

            UpdateWinPEStatus("USB creation complete.", $"Boot media copied to {bootRoot}; image storage available at {dataRoot}", displayAsCreation:=True)
            MessageBox.Show($"WinPE boot media was created on {bootRoot} with an images partition at {dataRoot}.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Information)
        Catch ex As Exception
            MessageBox.Show("Failed to create USB media: " & ex.Message, "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
        Finally
            StopDismIndicator()
            ClearWinPEStatus()
            EnableAllControls()
        End Try
    End Function

    Private Async Function PrepareUsbDiskAsync(disk As DiskInfo, bootLetter As Char, dataLetter As Char, bootVolumeLabel As String, dataVolumeLabel As String) As Task(Of Boolean)
        Dim bootPartitionBytes = CalculateBootPartitionSizeBytes(disk.SizeBytes)
        If bootPartitionBytes <= 0 Then
            MessageBox.Show("The selected disk is too small to create separate WinPE and Images partitions.", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
            Return False
        End If

        Dim bootPartitionSizeMb = Math.Max(512, CInt(bootPartitionBytes \ (1024 * 1024)))
        Dim scriptPath = Path.Combine(Path.GetTempPath(), $"dism-lab-diskpart-{Guid.NewGuid():N}.txt")
        Dim bootLetterUpper = Char.ToUpperInvariant(bootLetter)
        Dim dataLetterUpper = Char.ToUpperInvariant(dataLetter)
        Dim bootLabel = If(String.IsNullOrWhiteSpace(bootVolumeLabel), WinPeBootVolumeLabel, bootVolumeLabel)
        Dim dataLabel = If(String.IsNullOrWhiteSpace(dataVolumeLabel), WinPeDataVolumeLabel, dataVolumeLabel)

        Dim scriptLines As String() = {
            $"select disk {disk.Number}",
            "clean",
            "convert MBR",
            "create partition primary size=4096",
            "active",
            $"format fs=FAT32 label=""{bootLabel}"" quick",
            "active",
            $"assign letter={bootLetterUpper}",
            "create partition primary",
            $"format fs=ntfs label=""{dataLabel}"" quick",
            $"assign letter={dataLetterUpper}",
            "exit"
        }

        Await File.WriteAllLinesAsync(scriptPath, scriptLines)

        Dim result = Await RunCommandAsync("diskpart.exe", $"/s ""{scriptPath}""")

        Try
            File.Delete(scriptPath)
        Catch
        End Try

        If result.ExitCode <> 0 Then
            Dim detail = If(String.IsNullOrWhiteSpace(result.StdErr), result.StdOut, result.StdErr)
            MessageBox.Show($"Disk preparation failed:{Environment.NewLine}{detail}", "WinPE", MessageBoxButton.OK, MessageBoxImage.Error)
            Return False
        End If

        Return True
    End Function

    Private Async Function WaitForDriveReadyAsync(driveLetter As Char, timeout As TimeSpan) As Task(Of Boolean)
        Dim deadline = DateTime.UtcNow + timeout
        Dim root = String.Format("{0}:\", Char.ToUpperInvariant(driveLetter))

        Do
            Try
                If Directory.Exists(root) Then
                    Return True
                End If
            Catch
            End Try

            If DateTime.UtcNow >= deadline Then
                Exit Do
            End If

            Await Task.Delay(500)
        Loop

        Return False
    End Function

    Private Async Function CopyWinPeMediaAsync(destinationRoot As String) As Task
        Await Task.Run(Sub()
                           CopyDirectoryTree(WinPeMediaDirectory, destinationRoot)
                       End Sub)
    End Function

    ' Copy the WinPE media tree while emitting coarse progress updates.
    Private Sub CopyDirectoryTree(source As String, destination As String)
        If String.IsNullOrWhiteSpace(source) OrElse String.IsNullOrWhiteSpace(destination) Then
            Throw New InvalidOperationException("Invalid source or destination for WinPE media copy.")
        End If

        Dim normalizedSource = source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        Directory.CreateDirectory(destination)

        For Each dirPath In Directory.GetDirectories(normalizedSource, "*", System.IO.SearchOption.AllDirectories)
            Dim relative = dirPath.Substring(normalizedSource.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            Dim targetDir = If(String.IsNullOrEmpty(relative), destination, Path.Combine(destination, relative))
            Directory.CreateDirectory(targetDir)
        Next

        Dim files = Directory.GetFiles(normalizedSource, "*", System.IO.SearchOption.AllDirectories)
        If files.Length = 0 Then
            UpdateWinPEStatus("Copying WinPE media...", "No files to copy.", displayAsCreation:=True)
            Return
        End If

        Dim processed = 0
        For Each srcFile In files
            processed += 1
            Dim relative = srcFile.Substring(normalizedSource.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            Dim targetFile = Path.Combine(destination, relative)
            Dim targetDir = Path.GetDirectoryName(targetFile)
            If Not String.IsNullOrEmpty(targetDir) Then
                Directory.CreateDirectory(targetDir)
            End If

            File.Copy(srcFile, targetFile, True)

            If processed Mod 25 = 0 OrElse processed = files.Length Then
                UpdateWinPEStatus("Copying WinPE media...", $"{processed}/{files.Length} files", displayAsCreation:=True)
            End If
        Next
    End Sub

    Private Sub OpenMountFolderButton_Click(sender As Object, e As RoutedEventArgs)
        Dim mountPath As String = Nothing
        If Not EnsureMountDirectory(mountPath) Then
            Return
        End If

        Try
            Process.Start(New ProcessStartInfo With {
                .FileName = mountPath,
                .UseShellExecute = True
            })
        Catch ex As Exception
            MessageBox.Show("Unable to open mount directory: " & ex.Message, "Mount Folder", MessageBoxButton.OK, MessageBoxImage.Error)
        End Try
    End Sub

    Private Sub ClearButton_Click(sender As Object, e As RoutedEventArgs)
        If _operationInProgress Then
            Return
        End If

        _wimPath = Nothing
        _imageSizes.Clear()
        _wimImageMetadata.Clear()
        Interlocked.Increment(_selectedWimDetailGeneration)
        _isMounted = False

        If WimImagesListBox IsNot Nothing Then
            WimImagesListBox.UnselectAll()
            WimImagesListBox.Items.Clear()
            WimImagesListBox.Visibility = Visibility.Collapsed
        End If

        HideLogReadOut()
        ResetMountUi()
        UpdateWindowTitle()

        ' Immediately sync all action buttons with the cleared state
        EnableAllControls()
    End Sub

    ' ==================== LOG FILE HANDLING ====================

    ' Load and display log file after operations
    Private Async Function LoadAndDisplayLogFileAsync(mountPath As String) As Task
        If Log_read_out Is Nothing Then Return

        Dim logPath = GetLogFilePath(mountPath)

        ' Clear listbox and reset selection mode
        Log_read_out.Items.Clear()
        Log_read_out.SelectionMode = SelectionMode.Single

        If Not File.Exists(logPath) Then
            Log_read_out.Visibility = Visibility.Collapsed
            Return
        End If

        Try
            Dim lines = Await Task.Run(Of String())(Function() File.ReadAllLines(logPath))

            For Each line In lines
                If Not String.IsNullOrWhiteSpace(line) Then
                    Log_read_out.Items.Add(line)
                End If
            Next

            If Log_read_out.Items.Count > 0 Then
                Log_read_out.Visibility = Visibility.Visible
            End If
        Catch ex As Exception
            Debug.WriteLine($"Failed to read log file: {ex.Message}")
        End Try
    End Function

    ' Enhanced LoadLogFileAsync to support display mode
    Private Async Function LoadLogFileAsync(mountPath As String) As Task
        Await LoadAndDisplayLogFileAsync(mountPath)
    End Function

    ' Hide Log_read_out after unmounting
    Private Sub HideLogReadOut()
        If Log_read_out IsNot Nothing Then
            Log_read_out.Visibility = Visibility.Collapsed
            Log_read_out.Items.Clear()
        End If
    End Sub

    ' ==================== UNIFIED UNMOUNT FUNCTION ====================

    ' Unified unmount function for operations
    Private Async Function UnmountAfterOperationAsync(mountPath As String, commit As Boolean) As Task
        If Not _isMounted Then Return

        Dim initialSize As Long = 0
        Try
            initialSize = Await Task.Run(Function() GetDirectorySize(mountPath))
        Catch
        End Try

        _expectedMountSizeBytes = initialSize
        PrepareUnmountProgressUi(initialSize)

        Dim commitSwitch As String = If(commit, "/Commit", "/Discard")
        Dim unmountArgs = $"/Unmount-Image /MountDir:""" & mountPath & """ " & commitSwitch

        _mountMonitorCts = New CancellationTokenSource()
        Dim monitorTask = MonitorUnmountDirAsync(mountPath, _mountMonitorCts.Token)

        Dim result = Await RunUnmountWithLockRecoveryAsync(mountPath, unmountArgs)

        _mountMonitorCts.Cancel()
        Try
            Await Task.WhenAny(monitorTask, Task.Delay(2000))
        Catch
        End Try

        If result.ExitCode = 0 Then
            _isMounted = False
            UpdateWindowTitle()
            UpdateMountUi()
            HideLogReadOut()

            ' Show success notification in progress panel
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Text = "100%"
                MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
            End If

            ' Wait 3 seconds to show success, then reset
            Await Task.Delay(3000)

            ' Reset text color before hiding
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Foreground = New SolidColorBrush(Color.FromRgb(&HCC, &HCC, &HCC))
            End If

            ResetMountProgressUi()

            Await RunDismSimpleAsync(" /Cleanup-Mountpoints")
        Else
            MessageBox.Show("Failed to unmount image: " & result.StdErr, "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
        End If

        ResetMountProgressUi()
    End Function

    ' ==================== EXPORT DRIVERS FUNCTIONALITY (OPTIONAL) ====================
    ' NOTE: Only include this if you have an ExportDriversButton in your UI

    Private Async Sub ExportDriversButton_Click(sender As Object, e As RoutedEventArgs)
        If Not ValidateSingleSelection("export drivers") Then
            Return
        End If

        DisableAllControls() ' ✅ Updated






        Try
            Await ExportDriversAsync()
        Finally
            EnableAllControls() ' ✅ Updated
        End Try
    End Sub

    Private Async Function ExportDriversAsync() As Task
        If Not IsAdministrator() Then
            MessageBox.Show("Administrator privileges required.", "DISM", MessageBoxButton.OK, MessageBoxImage.Warning)
            Return
        End If

        Dim idx As Integer
        If Not TryGetSelectedIndex(idx) Then
            MessageBox.Show("Could not parse selected index.", "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End If

        ' Show folder dialog
        Dim folderDialog As New WinForms.FolderBrowserDialog() With {
            .Description = "Select destination folder for exported drivers",
            .ShowNewFolderButton = True
        }

        If folderDialog.ShowDialog() <> WinForms.DialogResult.OK Then
            Return
        End If

        Dim destinationPath = folderDialog.SelectedPath

        If String.IsNullOrWhiteSpace(destinationPath) Then
            MessageBox.Show("Invalid destination path selected.", "Error", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End If

        Dim needsMount = Not _isMounted
        Dim mountPath As String = Nothing
        If Not EnsureMountDirectory(mountPath) Then
            Return
        End If

        Try
            DisableMountControls()

            If needsMount Then
                If Not Await MountImageForOperationAsync(mountPath, idx, True) Then ' Read-only
                    MessageBox.Show("Failed to mount image. Driver export cancelled.", "DISM", MessageBoxButton.OK, MessageBoxImage.Error)
                    UpdateMountDirState()
                    Return
                End If
            End If

            ' Export drivers
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Text = "Exporting..."
                MountSizeProgressTextDetail.Text = "Extracting drivers from mounted image"
                MountSizeProgressText.Visibility = Visibility.Visible
                MountSizeProgressTextDetail.Visibility = Visibility.Visible
            End If

            Dim args = $"/Image:""{mountPath}"" /Export-Driver /Destination:""" & destinationPath & """"
            Dim result = Await RunDismSimpleAsync(args)

            If result.ExitCode = 0 Then
                If MountSizeProgressText IsNot Nothing Then
                    MountSizeProgressText.Text = "100%"
                    MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
                    MountSizeProgressTextDetail.Text = "Driver export complete"
                End If

                Await Task.Delay(3000)

                If MountSizeProgressText IsNot Nothing Then
                    MountSizeProgressText.Foreground = New SolidColorBrush(Color.FromRgb(&HCC, &HCC, &HCC))
                End If

                ResetMountProgressUi()
            Else
                MessageBox.Show($"Driver export failed (code {result.ExitCode}):{Environment.NewLine}{result.StdErr}",
                   "DISM",
                   MessageBoxButton.OK,
                   MessageBoxImage.Error)
                ResetMountProgressUi()
            End If

            If needsMount Then
                Await UnmountAfterOperationAsync(mountPath, False) ' Discard (read-only)
            End If

        Catch ex As Exception
            MessageBox.Show($"Error during driver export:{Environment.NewLine}{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error)
            ResetMountProgressUi()
        Finally
            UpdateMountDirState()
        End Try
    End Function

    ' ==================== FINALIZATION ====================

    ' Generic reset mount UI
    Private Sub ResetMountUi()
        If MountSizeProgressText IsNot Nothing Then
            MountSizeProgressText.Text = " "
            MountSizeProgressText.Visibility = Visibility.Hidden
        End If
        If MountSizeProgressTextDetail IsNot Nothing Then
            MountSizeProgressTextDetail.Text = ""
            MountSizeProgressTextDetail.Visibility = Visibility.Hidden
        End If
        UpdateWindowTitle()
        UpdateActionButtonsState()
        UpdateMountDirState()
    End Sub

    ' For unmount / cleanup
    Private Async Function FinalizeUnmountAsync(mountPath As String) As Task
        ' Aggressive cleanup: try to delete all files and folders in mount path
        If Directory.Exists(mountPath) Then
            Try
                For Each filePath In Directory.GetFiles(mountPath, "*", SearchOption.AllDirectories)
                    Try
                        File.Delete(filePath)
                    Catch
                    End Try
                Next
                For Each dirPath In Directory.GetDirectories(mountPath, "*", SearchOption.AllDirectories)
                    Try
                        Directory.Delete(dirPath, True)
                    Catch
                    End Try
                Next
            Catch ex As Exception
                ' Ignore errors during aggressive cleanup
            End Try
        End If

        ' Finally, unmount and cleanup mountpoints
        Dim unmountArguments = $"/Unmount-Image /MountDir:""{mountPath}"" /Discard"
        Await RunUnmountWithLockRecoveryAsync(mountPath, unmountArguments)
        Await RunDismSimpleAsync(" /Cleanup-Mountpoints")
    End Function

    ' New generic log reader for async operations
    Private Async Function ReadLogFileAsync(filePath As String, targetTextBox As TextBox) As Task
        If String.IsNullOrWhiteSpace(filePath) OrElse Not File.Exists(filePath) Then
            Return
        End If

        Try
            ' Read all lines asynchronously
            Dim lines = Await File.ReadAllLinesAsync(filePath)

            ' Update UI in a background task
            Await Dispatcher.InvokeAsync(Sub()
                                             targetTextBox.Clear()
                                             For Each line In lines
                                                 targetTextBox.AppendText(line & Environment.NewLine)
                                             Next
                                         End Sub, DispatcherPriority.Background)
        Catch ex As Exception
            Debug.WriteLine($"Error reading log file: {ex.Message}")
        End Try
    End Function

    Private Sub Log_read_out_Drop(sender As Object, e As DragEventArgs)
        If Log_read_out Is Nothing OrElse Not e.Data.GetDataPresent(DataFormats.FileDrop) Then
            Return
        End If

        Dim droppedFiles = TryCast(e.Data.GetData(DataFormats.FileDrop), String())
        If droppedFiles Is Nothing OrElse droppedFiles.Length = 0 Then
            Return
        End If

        EnsureWinPeDirectories()

        For Each filePath In droppedFiles
            If String.IsNullOrWhiteSpace(filePath) OrElse Not File.Exists(filePath) Then
                Continue For
            End If

            Try
                Dim fileName = Path.GetFileName(filePath)
                Dim destination = Path.Combine(WinPEMountDir, fileName)
                File.Copy(filePath, destination, True)
                Log_read_out.Items.Add($"Copied: {fileName}")
            Catch ex As Exception
                Log_read_out.Items.Add($"Copy failed: {ex.Message}")
            End Try
        Next

        If Log_read_out.Items.Count > 0 Then
            Log_read_out.Visibility = Visibility.Visible
        End If
    End Sub

    Private Sub Log_read_out_KeyDown(sender As Object, e As KeyEventArgs)
        If Log_read_out Is Nothing OrElse e.Key <> Key.Delete Then
            Return
        End If

        Dim selected = Log_read_out.SelectedItems.Cast(Of Object)().ToList()
        If selected.Count = 0 AndAlso Log_read_out.Items.Count > 0 Then
            Log_read_out.Items.RemoveAt(Log_read_out.Items.Count - 1)
            Return
        End If

        For Each item In selected
            Log_read_out.Items.Remove(item)
        Next
    End Sub

    Private Sub UpdateWinPEUiState()
        Dim hasManifest = _labPeManifest IsNot Nothing

        If WinPEStatusText IsNot Nothing Then
            If hasManifest Then
                Dim archToken = If(String.IsNullOrWhiteSpace(_labPeManifest.Architecture), "Unknown", _labPeManifest.Architecture.ToUpperInvariant())
                Dim timestampText As String = String.Empty
                If _labPeManifest.GeneratedOn.HasValue Then
                    Dim localStamp = _labPeManifest.GeneratedOn.Value.ToLocalTime()
                    timestampText = $" ({localStamp:G})"
                End If
                Dim checkMark = ChrW(&H2713)
                WinPEStatusText.Text = $"{checkMark} WinPE {archToken}{timestampText}"
                WinPEStatusText.Visibility = Visibility.Visible
            Else
                WinPEStatusText.Text = String.Empty
                WinPEStatusText.Visibility = Visibility.Collapsed
            End If
        End If

        ' ✅ Create WinPE button: Disabled when mount directory is not empty or when already mounted
        If _CreateWinPE IsNot Nothing Then
            _CreateWinPE.IsEnabled = _isWinPeMountDirEmpty AndAlso Not _operationInProgress AndAlso Not _isMounted
        End If

        ' ✅ Create USB button: Disabled when mount directory is not empty
        If CreateUsbButton IsNot Nothing Then
            CreateUsbButton.Visibility = If(hasManifest, Visibility.Visible, Visibility.Collapsed)
            CreateUsbButton.IsEnabled = hasManifest AndAlso _isWinPeMountDirEmpty AndAlso Not _operationInProgress
        End If
    End Sub

    ' ==================== CAPTURE SYSTEM DRIVERS ====================

    Private Async Sub CaptureSystemDriversButton_Click(sender As Object, e As RoutedEventArgs)
        ' Save ALL current button states before operation (standalone operation that doesn't affect WIM/WinPE)
        Dim clearButtonWasEnabled = If(ClearButton IsNot Nothing, ClearButton.IsEnabled, False)
        Dim createWinPeWasEnabled = If(_CreateWinPE IsNot Nothing, _CreateWinPE.IsEnabled, False)
        Dim createUsbWasEnabled = If(CreateUsbButton IsNot Nothing, CreateUsbButton.IsEnabled, False)

        DisableAllControls()

        Try
            Await CaptureSystemDriversAsync()
        Finally
            EnableAllControls()

            ' Force restore button states AFTER EnableAllControls completes
            ' This ensures they're not overridden by UpdateWinPEUiState or RestoreMountButtonState
            If ClearButton IsNot Nothing Then
                ClearButton.IsEnabled = clearButtonWasEnabled
            End If
            If _CreateWinPE IsNot Nothing Then
                _CreateWinPE.IsEnabled = createWinPeWasEnabled
            End If
            If CreateUsbButton IsNot Nothing Then
                CreateUsbButton.IsEnabled = createUsbWasEnabled
            End If
        End Try
    End Sub

    Private Async Function CaptureSystemDriversAsync() As Task
        If Not IsAdministrator() Then
            MessageBox.Show("Administrator privileges required to capture system drivers.", "DISM", MessageBoxButton.OK, MessageBoxImage.Warning)
            Return
        End If

        ' Show proper folder browser dialog
        Dim folderDialog As New WinForms.FolderBrowserDialog() With {
            .Description = "Select destination folder for captured system drivers",
            .ShowNewFolderButton = True,
            .SelectedPath = "C:\Drivers"
        }

        If folderDialog.ShowDialog() <> WinForms.DialogResult.OK Then
            Return
        End If

        Dim destinationPath = folderDialog.SelectedPath

        If String.IsNullOrWhiteSpace(destinationPath) Then
            MessageBox.Show("Invalid destination path selected.", "Error", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End If

        ' Create destination folder if it doesn't exist
        Try
            If Not Directory.Exists(destinationPath) Then
                Directory.CreateDirectory(destinationPath)
            End If
        Catch ex As Exception
            MessageBox.Show($"Failed to create destination folder:{Environment.NewLine}{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error)
            Return
        End Try

        Try
            ' Update progress UI
            If MountSizeProgressText IsNot Nothing Then
                MountSizeProgressText.Text = "Scanning..."
                MountSizeProgressTextDetail.Text = "Capturing system drivers"
                MountSizeProgressText.Visibility = Visibility.Visible
                MountSizeProgressTextDetail.Visibility = Visibility.Visible
            End If

            ' Run DISM to export drivers from the online system
            Dim args = $"/Online /Export-Driver /Destination:""{destinationPath}"""
            Dim result = Await RunDismSimpleAsync(args)

            If result.ExitCode = 0 Then
                ' Parse driver counts from DISM output
                Dim driversFound As Integer = 0
                Dim driversCaptured As Integer = 0

                ' Debug: Log the output to see the actual format
                Debug.WriteLine("DISM Export-Driver Output:")
                Debug.WriteLine(result.StdOut)

                ' Try multiple patterns to match different DISM output formats
                ' Look for patterns like:
                ' "Exporting 1 of 150 - oem0.inf"
                ' "Exporting driver packages..."
                ' Count the "Exporting X of Y" lines to get the total
                Dim exportingMatches = System.Text.RegularExpressions.Regex.Matches(result.StdOut, "Exporting\s+(\d+)\s+of\s+(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)

                If exportingMatches.Count > 0 Then
                    ' Get the last match which should have the final count
                    Dim lastMatch = exportingMatches(exportingMatches.Count - 1)
                    Integer.TryParse(lastMatch.Groups(2).Value, driversFound)
                    Integer.TryParse(lastMatch.Groups(1).Value, driversCaptured)
                End If

                ' Alternative: Look for summary lines
                If driversFound = 0 Then
                    Dim foundMatch = System.Text.RegularExpressions.Regex.Match(result.StdOut, "(?:Total\s+)?driver\s+packages?\s+(?:found|scanned)\s*[:：]\s*(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    If foundMatch.Success Then
                        Integer.TryParse(foundMatch.Groups(1).Value, driversFound)
                    End If
                End If

                If driversCaptured = 0 Then
                    Dim exportedMatch = System.Text.RegularExpressions.Regex.Match(result.StdOut, "(?:Total\s+)?(?:driver\s+packages?\s+)?(?:successfully\s+)?exported\s*[:：]\s*(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    If exportedMatch.Success Then
                        Integer.TryParse(exportedMatch.Groups(1).Value, driversCaptured)
                    End If
                End If

                ' Success
                If MountSizeProgressText IsNot Nothing Then
                    MountSizeProgressText.Text = "100%"
                    MountSizeProgressText.Foreground = New SolidColorBrush(Colors.LimeGreen)
                    If driversFound > 0 OrElse driversCaptured > 0 Then
                        MountSizeProgressTextDetail.Text = $"System driver capture complete{Environment.NewLine}{driversCaptured} of {driversFound} drivers captured"
                    Else
                        MountSizeProgressTextDetail.Text = "System driver capture complete"
                    End If
                End If

                Await Task.Delay(3000)

                If MountSizeProgressText IsNot Nothing Then
                    MountSizeProgressText.Foreground = New SolidColorBrush(Color.FromRgb(&HCC, &HCC, &HCC))
                End If

                ResetMountProgressUi()

                Dim summaryMessage As String
                If driversFound > 0 OrElse driversCaptured > 0 Then
                    summaryMessage = $"System drivers successfully captured to:{Environment.NewLine}{destinationPath}{Environment.NewLine}{Environment.NewLine}Drivers found: {driversFound}{Environment.NewLine}Drivers captured: {driversCaptured}"
                Else
                    ' If we couldn't parse the counts, count the .inf files in the destination
                    Dim infFiles = Directory.GetFiles(destinationPath, "*.inf", SearchOption.AllDirectories)
                    If infFiles.Length > 0 Then
                        summaryMessage = $"System drivers successfully captured to:{Environment.NewLine}{destinationPath}{Environment.NewLine}{Environment.NewLine}Driver packages captured: {infFiles.Length}"
                    Else
                        summaryMessage = $"System drivers successfully captured to:{Environment.NewLine}{destinationPath}"
                    End If
                End If

                MessageBox.Show(summaryMessage,
                                "Success",
                                MessageBoxButton.OK,
                                MessageBoxImage.Information)
            Else
                MessageBox.Show($"System driver capture failed (code {result.ExitCode}):{Environment.NewLine}{result.StdErr}",
                   "DISM",
                   MessageBoxButton.OK,
                   MessageBoxImage.Error)
                ResetMountProgressUi()
            End If

        Catch ex As Exception
            MessageBox.Show($"Error during system driver capture:{Environment.NewLine}{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error)
            ResetMountProgressUi()
        End Try
    End Function

    <DllImport("kernel32.dll", CharSet:=CharSet.Unicode, SetLastError:=True, EntryPoint:="CreateFileW")>
    Private Shared Function CreateFile(fileName As String,
                                      desiredAccess As UInteger,
                                      shareMode As UInteger,
                                      securityAttributes As IntPtr,
                                      creationDisposition As UInteger,
                                      flagsAndAttributes As UInteger,
                                      templateFile As IntPtr) As SafeFileHandle
    End Function

    <DllImport("rstrtmgr.dll", CharSet:=CharSet.Unicode)>
    Private Shared Function RmStartSession(ByRef sessionHandle As UInteger, sessionFlags As Integer, sessionKey As StringBuilder) As Integer
    End Function

    <DllImport("rstrtmgr.dll", CharSet:=CharSet.Unicode)>
    Private Shared Function RmRegisterResources(sessionHandle As UInteger,
                                                fileCount As UInteger,
                                                <MarshalAs(UnmanagedType.LPArray, ArraySubType:=UnmanagedType.LPWStr)> fileNames As String(),
                                                applicationCount As UInteger,
                                                applications As IntPtr,
                                                serviceCount As UInteger,
                                                serviceNames As IntPtr) As Integer
    End Function

    <DllImport("rstrtmgr.dll", EntryPoint:="RmGetList")>
    Private Shared Function RmGetListCount(sessionHandle As UInteger,
                                           ByRef processInfoNeeded As UInteger,
                                           ByRef processInfoCount As UInteger,
                                           processInfo As IntPtr,
                                           ByRef rebootReasons As UInteger) As Integer
    End Function

    <DllImport("rstrtmgr.dll", EntryPoint:="RmGetList", CharSet:=CharSet.Unicode)>
    Private Shared Function RmGetList(sessionHandle As UInteger,
                                      ByRef processInfoNeeded As UInteger,
                                      ByRef processInfoCount As UInteger,
                                      <Out> processInfo As RestartManagerProcessInfo(),
                                      ByRef rebootReasons As UInteger) As Integer
    End Function

    <DllImport("rstrtmgr.dll")>
    Private Shared Function RmEndSession(sessionHandle As UInteger) As Integer
    End Function

    <DllImport("dwmapi.dll", PreserveSig:=True)>
    Private Shared Function DwmSetWindowAttribute(hwnd As IntPtr, attr As Integer, ByRef attrValue As Integer, attrSize As Integer) As Integer
    End Function
End Class