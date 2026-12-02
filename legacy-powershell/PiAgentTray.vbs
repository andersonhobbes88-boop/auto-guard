' PiAgentTray.vbs -- launches the PiAgent tray daemon with no console window at all.
' ASCII only on purpose: VBScript files are read as ANSI/UTF-16 and Chinese text here
' would render as mojibake on a GBK system.
Option Explicit

Dim fso, shell, baseDir, ps1, cmd
Set fso = CreateObject("Scripting.FileSystemObject")
Set shell = CreateObject("WScript.Shell")

baseDir = fso.GetParentFolderName(WScript.ScriptFullName)
ps1 = fso.BuildPath(baseDir, "PiAgentTray.ps1")

If Not fso.FileExists(ps1) Then
    MsgBox "PiAgentTray.ps1 not found next to this launcher:" & vbCrLf & ps1, 16, "PiAgent"
    WScript.Quit 1
End If

cmd = "powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File """ & ps1 & """"

' 0 = hidden window, False = do not wait
shell.Run cmd, 0, False
