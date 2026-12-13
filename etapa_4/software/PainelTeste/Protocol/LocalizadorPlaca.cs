using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace PainelTeste.Protocol;

/// <summary>
/// Diz em que portas seriais a placa pode estar.
/// </summary>
/// <remarks>
/// A placa usa a USB nativa do ESP32-S3 — o periférico USB-Serial-JTAG do
/// próprio chip — e se apresenta ao sistema com
/// o código de fabricante da Espressif, VID 303A. É por ele que a porta é
/// reconhecida, e não pelo nome: COM3 hoje pode ser COM7 amanhã, em outro
/// computador ou em outra entrada USB.
///
/// Ser da Espressif não prova que é esta placa. Qualquer ESP32 com USB nativa
/// tem o mesmo VID, e o carregador de inicialização do chip também — é ele que
/// aparece durante a gravação do firmware. Por isso o que sai daqui são
/// candidatas. Quem confirma é a placa responder no protocolo; ver
/// <see cref="ConexaoAutomatica"/>.
///
/// Abrir qualquer porta para perguntar "é você?" ficou fora de questão, e por
/// mais de um motivo. Uma porta Bluetooth pode prender a abertura por
/// segundos. E abrir a porta de muitas placas de desenvolvimento as reinicia —
/// numa bancada com outro equipamento ligado por USB, a busca pela placa
/// derrubaria o vizinho.
/// Só se abre o que é da Espressif.
/// </remarks>
public static class LocalizadorPlaca
{
    /// <summary>Código de fabricante USB da Espressif.</summary>
    public const string VID = "303A";

    /// <summary>As portas presentes agora que podem ser a placa.</summary>
    public static IReadOnlyList<string> Candidatas()
    {
        string[] presentes;

        try
        {
            presentes = SerialPort.GetPortNames();
        }
        catch
        {
            return Array.Empty<string>();
        }

        if (presentes.Length == 0) return Array.Empty<string>();

        if (OperatingSystem.IsWindows()) return NoWindows(presentes);
        if (OperatingSystem.IsLinux())   return NoLinux(presentes);

        // macOS: sem um jeito simples de ler o fabricante, fica o nome, que já
        // separa a USB CDC das demais seriais. O protocolo descarta o resto.
        return presentes
            .Where(p => p.Contains("usbmodem", StringComparison.Ordinal))
            .ToArray();
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<string> NoWindows(string[] presentes)
    {
        var achadas = new List<string>();

        try
        {
            // Cada dispositivo USB que já passou por este computador deixa uma
            // chave aqui, com a porta COM que recebeu. Com a USB-Serial-JTAG o
            // dispositivo é composto, e a porta mora na interface 0 —
            // VID_303A&PID_1001&MI_00 —, daí comparar só o começo do nome.
            using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");

            if (usb == null) return achadas;

            foreach (var dispositivo in usb.GetSubKeyNames())
            {
                if (!dispositivo.StartsWith("VID_" + VID, StringComparison.OrdinalIgnoreCase))
                    continue;

                using var chave = usb.OpenSubKey(dispositivo);
                if (chave == null) continue;

                foreach (var instancia in chave.GetSubKeyNames())
                {
                    using var parametros = chave.OpenSubKey(instancia + @"\Device Parameters");

                    if (parametros?.GetValue("PortName") is not string porta) continue;

                    // A chave fica mesmo depois de o dispositivo sair. Só vale
                    // a porta que existe agora.
                    if (!presentes.Contains(porta, StringComparer.OrdinalIgnoreCase)) continue;
                    if (achadas.Contains(porta, StringComparer.OrdinalIgnoreCase))   continue;

                    achadas.Add(porta);
                }
            }
        }
        catch
        {
            // Registro fechado para este usuário: nenhuma candidata. A busca
            // tenta de novo daqui a pouco, e o aviso de desvio continua
            // dizendo que não há placa.
        }

        return achadas;
    }

    [SupportedOSPlatform("linux")]
    private static IReadOnlyList<string> NoLinux(string[] presentes)
    {
        var achadas = new List<string>();

        foreach (var porta in presentes)
        {
            try
            {
                // /sys/class/tty/ttyACM0/device aponta para a interface USB; o
                // fabricante está no dispositivo, um nível acima. O link é
                // resolvido antes de subir: ".." aplicado ao texto do caminho
                // subiria a partir do link, e não do destino.
                var link     = new DirectoryInfo($"/sys/class/tty/{Path.GetFileName(porta)}/device");
                var destino  = link.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                var aparelho = destino == null ? null : Path.GetDirectoryName(destino);

                if (aparelho == null) continue;

                var vid = File.ReadAllText(Path.Combine(aparelho, "idVendor")).Trim();

                if (vid.Equals(VID, StringComparison.OrdinalIgnoreCase)) achadas.Add(porta);
            }
            catch
            {
                // Porta sem dispositivo USB por trás: não é a placa.
            }
        }

        return achadas;
    }
}
