Set fso = CreateObject("Scripting.FileSystemObject")
Set shell = CreateObject("WScript.Shell")
baseDir = fso.GetParentFolderName(WScript.ScriptFullName)
exePath = baseDir & "\bin\Release\net7.0-windows\OmenTrackpadGuard.exe"
If fso.FileExists(exePath) Then
    shell.Run """" & exePath & """ --background", 0, False
End If
