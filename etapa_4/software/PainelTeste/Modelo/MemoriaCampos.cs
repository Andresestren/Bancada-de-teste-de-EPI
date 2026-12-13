using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace PainelTeste.Modelo;

/// <summary>
/// O que já foi digitado na identificação, para sugerir de novo.
/// </summary>
/// <remarks>
/// O operador quase sempre é o mesmo, e os modelos de protetor se repetem de
/// um ensaio para outro. Redigitar tudo a cada ensaio é tempo perdido e, pior,
/// é onde nascem as grafias diferentes do mesmo modelo — "X-3000", "X3000",
/// "x 3000" — que depois separam no relatório o que deveria aparecer junto.
/// Sugerir o que já foi escrito resolve as duas coisas.
///
/// A lista mais recente vem primeiro, sem repetição. A comparação ignora
/// maiúsculas, mas guarda a grafia da última vez que foi usada.
/// </remarks>
public sealed class MemoriaCampos
{
    /// <summary>Quantos valores guardar por campo.</summary>
    private const int LIMITE = 200;

    public string       UltimoOperador { get; set; } = "";
    public List<string> Operadores     { get; set; } = new();
    public List<string> Ordens         { get; set; } = new();
    public List<string> Modelos        { get; set; } = new();

    private static string Caminho => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DEFA", "memoria.json");

    private static readonly JsonSerializerOptions Formato = new() { WriteIndented = true };

    public static MemoriaCampos Carregar()
    {
        try
        {
            if (File.Exists(Caminho))
                return JsonSerializer.Deserialize<MemoriaCampos>(File.ReadAllText(Caminho))
                    ?? new MemoriaCampos();
        }
        catch
        {
            // Memória ilegível não impede ensaio nenhum: começa vazia
        }

        return new MemoriaCampos();
    }

    /// <summary>Guarda os valores de um ensaio que acabou de começar.</summary>
    /// <remarks>
    /// Na hora de começar, e não ao terminar: um ensaio retomado amanhã já
    /// precisa estar na memória hoje, e um ensaio abandonado no meio ainda é um
    /// modelo que existe.
    /// </remarks>
    public void Lembrar(string operador, string os, string modelo)
    {
        if (!string.IsNullOrWhiteSpace(operador)) UltimoOperador = operador.Trim();

        Adicionar(Operadores, operador);
        Adicionar(Ordens,     os);
        Adicionar(Modelos,    modelo);

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Caminho)!);
            File.WriteAllText(Caminho, JsonSerializer.Serialize(this, Formato));
        }
        catch
        {
            // Sem gravar, a sugestão some na próxima abertura. Nada se perde
            // do ensaio, que é o que importa.
        }
    }

    private static void Adicionar(List<string> lista, string valor)
    {
        if (string.IsNullOrWhiteSpace(valor)) return;

        var limpo = valor.Trim();

        lista.RemoveAll(v => string.Equals(v, limpo, StringComparison.OrdinalIgnoreCase));
        lista.Insert(0, limpo);

        if (lista.Count > LIMITE) lista.RemoveRange(LIMITE, lista.Count - LIMITE);
    }
}
