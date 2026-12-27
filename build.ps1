# Compila Arcalto.exe con el compilador de C# que ya trae Windows. No instala nada.
$ErrorActionPreference = 'Stop'
$src = Join-Path $PSScriptRoot 'src'
$net = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$refs = "$net\WPF\PresentationFramework.dll", "$net\WPF\PresentationCore.dll", "$net\WPF\WindowsBase.dll",
        'System.Xaml.dll', 'System.Security.dll', 'System.Management.dll', 'System.Web.Extensions.dll', 'System.Windows.Forms.dll', 'System.Drawing.dll', 'System.Xml.Linq.dll'
& "$net\csc.exe" /nologo /optimize+ /target:winexe /platform:x64 "/out:$PSScriptRoot\Arcalto.exe" `
    "/win32icon:$src\app.ico" "/win32manifest:$src\app.manifest" "/resource:$src\UI.xaml,UI.xaml" "/resource:$src\Nube.png,Nube.png" `
    ($refs | ForEach-Object { "/reference:$_" }) "$src\*.cs"
if ($LASTEXITCODE -ne 0) { throw 'La compilación falló.' }
Write-Output 'Listo: Arcalto.exe'

# El instalador lleva dentro solo la app. Nunca datos.json, cuentas ni medios: el arte de los juegos es de sus dueños.
& "$net\csc.exe" /nologo /optimize+ /target:winexe /platform:x64 "/out:$PSScriptRoot\Instalar Arcalto.exe" `
    "/win32icon:$src\app.ico" "/win32manifest:$src\app.manifest" "/resource:$PSScriptRoot\Arcalto.exe,Arcalto.exe" "/resource:$src\app.ico,app.ico" `
    /reference:System.Windows.Forms.dll /reference:System.Drawing.dll "$PSScriptRoot\instalador\Setup.cs"
if ($LASTEXITCODE -ne 0) { throw 'La compilación del instalador falló.' }
Write-Output 'Listo: Instalar Arcalto.exe'
