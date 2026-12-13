using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PainelTeste.Modelo;

/// <summary>
/// Um ensaio em andamento, como aparece na lista para continuar.
/// </summary>
public sealed record ResumoEnsaioAberto(
    string   Caminho,
    string   Os,
    string   Modelo,
    string   Operador,
    int      Fechadas,
    int      Total,
    DateTime UltimaAtividade)
{
    public string Titulo => $"OS {Os} · {Modelo}";

    public string Detalhe =>
        $"{Fechadas} de {Total} amostras · última em {UltimaAtividade:dd/MM HH:mm}";

    /// <remarks>
    /// Com todas as amostras fechadas, o que falta é só salvar: o programa foi
    /// fechado entre a última amostra e o botão Salvar.
    /// </remarks>
    public string TextoContinuar => Fechadas >= Total
        ? "Abrir para salvar"
        : $"Continuar — amostra {Fechadas + 1} de {Total}";
}

/// <summary>
/// Ensaios começados e não terminados, guardados entre um dia e outro.
/// </summary>
/// <remarks>
/// Um ensaio inteiro leva perto de três horas de bancada, e as cinco amostras
/// são cinco protetores diferentes: não há razão para que tenham de ser medidas
/// no mesmo dia. O que tem de ser feito de uma vez é cada amostra, com as suas
/// doze medições seguidas e o protetor sem ser desmontado.
///
/// Daí a regra que este arquivo implementa: grava-se o ensaio quando uma
/// amostra FECHA, e só as amostras fechadas. Uma amostra interrompida fica de
/// fora e é refeita inteira na volta.
///
/// Os arquivos ficam na pasta do usuário, ao lado dos ajustes, e não na pasta
/// de saída dos ensaios. A pasta de saída costuma ser de rede, e um ensaio em
/// andamento não pode depender de o servidor estar no ar.
/// </remarks>
public static class EnsaiosAbertos
{
    private static string Base => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DEFA");

    public static string Pasta       => Path.Combine(Base, "ensaios-abertos");
    public static string Descartados => Path.Combine(Base, "ensaios-descartados");

    /// <remarks>
    /// Aceita NaN e infinito. Uma medição com o sensor de ambiente fora do ar
    /// chega com temperatura NaN, e o padrão do serializador é recusar o
    /// arquivo inteiro por causa dela: a amostra se perderia por um número
    /// que de qualquer forma não existe.
    /// </remarks>
    private static readonly JsonSerializerOptions Formato = new()
    {
        WriteIndented  = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    // ----- O formato no disco ----------------------------------------------
    //
    // Separado das classes de tela de propósito. Amostra e Ensaio carregam
    // estado de interface — notificação, gráfico, médias calculadas — e
    // serializá-las direto amarraria o arquivo de hoje à tela de hoje. Este
    // formato só tem o que foi medido; o resto se recalcula ao carregar.

    private sealed record AmostraSalva(int Numero, List<Medicao> Medicoes);

    private sealed record EnsaioSalvo(
        string   Os,
        string   Operador,
        string   Modelo,
        string   Tipo,
        DateTime Iniciado,
        int      MedicoesPorAmostra,
        int      TempoLeituraS,
        int      TotalAmostras,
        bool     ForaDaNorma,
        bool     SemTravas,
        DateTime UltimaAtividade,
        List<AmostraSalva> Amostras);

    private static string CaminhoDe(Ensaio e) => Path.Combine(Pasta, e.NomeArquivo + ".json");

    /// <summary>
    /// Grava o ensaio com as amostras fechadas.
    /// </summary>
    /// <remarks>
    /// Escreve num arquivo temporário e só então troca pelo definitivo. Se o
    /// computador desligar no meio da gravação, sobra o arquivo da amostra
    /// anterior, inteiro — e não um arquivo cortado que perderia tudo.
    /// </remarks>
    /// <returns>Vazio se gravou; o motivo, se não.</returns>
    public static string Salvar(Ensaio e)
    {
        try
        {
            Directory.CreateDirectory(Pasta);

            var salvo = new EnsaioSalvo(
                e.Os, e.Operador, e.Modelo, e.Tipo, e.Iniciado,
                e.MedicoesPorAmostra, e.TempoLeituraS, e.TotalAmostras,
                e.ForaDaNorma, e.SemTravas,
                DateTime.Now,
                e.Fechadas
                 .Select(a => new AmostraSalva(a.Numero, a.Medicoes.ToList()))
                 .ToList());

            var destino    = CaminhoDe(e);
            var temporario = destino + ".tmp";

            File.WriteAllText(temporario, JsonSerializer.Serialize(salvo, Formato));
            File.Move(temporario, destino, overwrite: true);

            return "";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Os ensaios abertos, do mais recente para o mais antigo.</summary>
    /// <remarks>
    /// Arquivo ilegível é pulado, e não derruba a lista: um arquivo estragado
    /// não pode esconder os outros ensaios em andamento.
    /// </remarks>
    public static IReadOnlyList<ResumoEnsaioAberto> Listar()
    {
        if (!Directory.Exists(Pasta)) return Array.Empty<ResumoEnsaioAberto>();

        var achados = new List<ResumoEnsaioAberto>();

        foreach (var caminho in Directory.GetFiles(Pasta, "*.json"))
        {
            try
            {
                var s = JsonSerializer.Deserialize<EnsaioSalvo>(File.ReadAllText(caminho), Formato);
                if (s == null) continue;

                achados.Add(new ResumoEnsaioAberto(
                    caminho, s.Os, s.Modelo, s.Operador,
                    s.Amostras.Count, s.TotalAmostras, s.UltimaAtividade));
            }
            catch
            {
                // Ilegível: fica onde está, para alguém olhar, mas fora da lista
            }
        }

        return achados.OrderByDescending(r => r.UltimaAtividade).ToArray();
    }

    /// <summary>Reconstrói o ensaio a partir do arquivo.</summary>
    public static Ensaio? Carregar(string caminho)
    {
        try
        {
            var s = JsonSerializer.Deserialize<EnsaioSalvo>(File.ReadAllText(caminho), Formato);
            if (s == null) return null;

            var e = new Ensaio(s.Os, s.Operador, s.Modelo, s.Tipo, s.Iniciado,
                               s.MedicoesPorAmostra, s.TempoLeituraS, s.TotalAmostras,
                               s.ForaDaNorma, s.SemTravas);

            foreach (var a in s.Amostras.OrderBy(a => a.Numero))
            {
                var amostra = e.Abrir(a.Numero);
                foreach (var m in a.Medicoes) amostra.Registrar(m);
            }

            return e;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Ensaio terminado e salvo: sai da lista de abertos.</summary>
    public static void Concluir(Ensaio e)
    {
        try { File.Delete(CaminhoDe(e)); } catch { /* sobra o arquivo, nada se perde */ }
    }

    /// <summary>
    /// Tira o ensaio da lista, sem apagar.
    /// </summary>
    /// <remarks>
    /// Move para outra pasta em vez de apagar. Descartar é um clique, e um
    /// clique errado não pode custar três horas de bancada: o arquivo continua
    /// lá, fora da lista, para quem precisar recuperar.
    /// </remarks>
    /// <returns>Falso se não conseguiu mover; o ensaio continua na lista.</returns>
    public static bool Descartar(string caminho)
    {
        try
        {
            Directory.CreateDirectory(Descartados);
            File.Move(caminho, Path.Combine(Descartados, Path.GetFileName(caminho)), overwrite: true);
            return true;
        }
        catch
        {
            // Não conseguiu mover: continua na lista, que é o lado seguro
            return false;
        }
    }
}
