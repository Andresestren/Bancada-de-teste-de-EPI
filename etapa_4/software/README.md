# Software

O programa do computador conduz o ensaio de força do arco, mostra o estado da bancada em tempo real e grava os resultados em arquivo CSV. Foi escrito em C# sobre o .NET 10, com interface em Avalonia 11.2, e foi desenvolvido e testado no Windows. A placa é encontrada sozinha quando o cabo USB é ligado, sem escolher porta. O funcionamento (fluxo do ensaio, telas e arquivo de saída) está descrito no [README da Etapa 4](../README.md#3-implementação-do-software), e as mensagens trocadas com a placa em [`Protocolo.md`](../Protocolo.md).

O código está em [`PainelTeste/`](PainelTeste):

| Pasta | Conteúdo |
| :--- | :--- |
| `Protocol/` | porta serial, leitura e conferência das linhas, envio de comandos e busca automática da placa |
| `Modelo/` | estado da bancada, ajustes, ensaio, amostras, medições e ensaios em aberto |
| `ViewModels/` | lógica das telas de Operação, Bancada e Ajustes |
| `Views/` | as telas, em XAML |
| `Estilo/` | cores e estilos da interface, seguindo a ANSI/ISA-101 |
| `tools/valida_bindings.py` | confere os nomes usados nas telas contra os ViewModels, porque um nome errado não dá erro de compilação no Avalonia |

## Como compilar e executar

1. Instale o SDK do .NET 10.
2. Dentro da pasta `PainelTeste`, rode `dotnet run`. O projeto também abre no Rider e no Visual Studio.
3. Para usar em outro computador, rode `publicar.bat`. Ele gera um único `PainelTeste.exe` que já leva o .NET junto, então o computador de destino não precisa instalar nada.

Os ajustes do procedimento ficam em `%APPDATA%\DEFA\ajustes.json`. Os ajustes do mecanismo (calibração, posições, correntes) ficam gravados na placa.

## Referências

1. AVALONIA UI. **Avalonia Documentation**. Disponível em: https://docs.avaloniaui.net/.
2. MICROSOFT. **Introduction to the MVVM Toolkit**. Disponível em: https://learn.microsoft.com/dotnet/communitytoolkit/mvvm/.
3. MICROSOFT. **SerialPort Class (System.IO.Ports)**. Disponível em: https://learn.microsoft.com/dotnet/api/system.io.ports.serialport.
4. INTERNATIONAL SOCIETY OF AUTOMATION. **ANSI/ISA-101.01-2015: Human Machine Interfaces for Process Automation Systems**. Research Triangle Park: ISA, 2015. Disponível em: https://www.isa.org/products/isa-101-01-2015-human-machine-interfaces-for.
