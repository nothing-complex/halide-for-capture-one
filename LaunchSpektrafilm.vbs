Option Explicit

Dim shell, files, powershell, command, code
Set shell = CreateObject("WScript.Shell")
Set files = CreateObject("Scripting.FileSystemObject")
shell.CurrentDirectory = files.GetParentFolderName(WScript.ScriptFullName)
powershell = shell.ExpandEnvironmentStrings("%SystemRoot%") & "\System32\WindowsPowerShell\v1.0\powershell.exe"
command = """" & powershell & """ -NoLogo -NoProfile -STA -WindowStyle Hidden -ExecutionPolicy Bypass -File "".\Start-Spektrafilm.ps1"" -Shortcut"
If WScript.Arguments.Count = 1 Then
    If WScript.Arguments.Item(0) = "-CheckOnly" Then command = command & " -CheckOnly"
End If

On Error Resume Next
code = shell.Run(command, 0, True)
If Err.Number <> 0 Then
    MsgBox "Could not start the Halide launcher. " & Err.Description, vbExclamation, "Halide - a spektrafilm powered plugin for Capture One"
    WScript.Quit 1
End If
WScript.Quit code
