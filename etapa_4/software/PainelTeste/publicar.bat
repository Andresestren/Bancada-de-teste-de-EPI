@echo off
REM ===========================================================================
REM  Gera um executavel do painel para rodar em outro computador
REM ===========================================================================
REM
REM  Rode este arquivo NESTE computador, que tem o SDK do .NET instalado. O
REM  computador de destino nao precisa de SDK, nem de Rider, nem do .NET: o
REM  runtime vai dentro do proprio executavel.
REM
REM  Em troca disso o arquivo fica grande, perto de cem megabytes. E o preco
REM  de nao depender de nada instalado do outro lado.
REM
REM  Resultado em:
REM    bin\Release\net10.0\win-x64\publish\PainelTeste.exe
REM
REM  Copie so esse .exe para o outro computador e execute.
REM ===========================================================================

cd /d "%~dp0"

echo.
echo  Publicando o painel para Windows 64 bits...
echo.

dotnet publish -c Release -r win-x64 ^
  --self-contained true ^
  -p:PublishSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true

if errorlevel 1 (
    echo.
    echo  A publicacao falhou. Confira se o SDK do .NET esta instalado:
    echo    dotnet --version
    echo.
    pause
    exit /b 1
)

echo.
echo ===========================================================================
echo  Pronto.
echo.
echo  O executavel esta em:
echo    %~dp0bin\Release\net10.0\win-x64\publish\PainelTeste.exe
echo.
echo  Copie esse arquivo para o outro computador e execute. Nada mais precisa
echo  ser instalado la.
echo.
echo  Na primeira execucao o Windows pode avisar que o aplicativo nao e
echo  reconhecido, porque ele nao tem assinatura digital. Clique em
echo  "Mais informacoes" e depois em "Executar assim mesmo".
echo ===========================================================================
echo.

explorer "%~dp0bin\Release\net10.0\win-x64\publish"

pause
