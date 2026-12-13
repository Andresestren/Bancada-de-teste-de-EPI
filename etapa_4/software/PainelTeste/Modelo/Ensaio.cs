using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PainelTeste.Modelo;

/// <summary>
/// Uma leitura de força, tomada no instante que a norma determina.
/// </summary>
/// <remarks>
/// Guarda o ambiente junto com a força, e não à parte, porque a temperatura no
/// momento da leitura é o que vale para a validade daquela medição — não a
/// média do ensaio.
/// </remarks>
public sealed record Medicao(
    int      Numero,
    DateTime Instante,
    double   ForcaN,
    double   TemperaturaC,
    double   UmidadePct);

/// <summary>Altura de uma barra do gráfico de dispersão, em pixels.</summary>
public sealed record Barra(double AlturaPx);

/// <summary>
/// Uma amostra e suas medições.
/// </summary>
public sealed partial class Amostra : ObservableObject
{
    public const double ALTURA_GRAFICO = 110;

    public Amostra(int numero) => Numero = numero;

    public int Numero { get; }

    private readonly List<Medicao> _medicoes = new();

    public IReadOnlyList<Medicao> Medicoes => _medicoes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoMedia))]
    [NotifyPropertyChangedFor(nameof(TextoDesvio))]
    [NotifyPropertyChangedFor(nameof(TextoFaixa))]
    [NotifyPropertyChangedFor(nameof(TextoAmbiente))]
    [NotifyPropertyChangedFor(nameof(Barras))]
    [NotifyPropertyChangedFor(nameof(LinhaMediaPx))]
    private int _registradas;

    public double Media  { get; private set; }
    public double Desvio { get; private set; }
    public double Menor  { get; private set; }
    public double Maior  { get; private set; }

    public double TemperaturaMedia { get; private set; }
    public double UmidadeMedia     { get; private set; }

    public string TextoMedia    => $"{Media:N2}";
    public string TextoDesvio   => $"{Desvio:N2}";
    public string TextoFaixa    => Registradas > 0 ? $"{Menor:N2} · {Maior:N2}" : "—";
    public string TextoAmbiente => Registradas > 0
        ? $"{TemperaturaMedia:N1} °C · {UmidadeMedia:N0} %"
        : "—";

    public void Registrar(Medicao m)
    {
        _medicoes.Add(m);
        Recalcular();

        // Dispara a notificação de tudo que depende da contagem
        Registradas = _medicoes.Count;
    }

    /// <summary>
    /// Média, desvio e extremos das medições desta amostra.
    /// </summary>
    /// <remarks>
    /// O desvio é o amostral, com divisor n−1: as doze medições são uma amostra
    /// do comportamento do protetor, não a população inteira. Com n pequeno a
    /// diferença entre os dois divisores não é desprezível.
    /// </remarks>
    private void Recalcular()
    {
        if (_medicoes.Count == 0)
        {
            Media = Desvio = Menor = Maior = 0;
            return;
        }

        var f = _medicoes.Select(m => m.ForcaN).ToArray();

        Media = f.Average();
        Menor = f.Min();
        Maior = f.Max();

        Desvio = f.Length > 1
            ? Math.Sqrt(f.Sum(v => (v - Media) * (v - Media)) / (f.Length - 1))
            : 0;

        TemperaturaMedia = _medicoes.Average(m => m.TemperaturaC);
        UmidadeMedia     = _medicoes.Average(m => m.UmidadePct);
    }

    /// <summary>
    /// As barras do gráfico de dispersão, uma por medição.
    /// </summary>
    /// <remarks>
    /// A escala não começa em zero, e isso é deliberado. Doze medições do mesmo
    /// protetor caem dentro de décimos de newton; numa escala desde o zero as
    /// doze barras ficariam idênticas e o gráfico não mostraria nada. O que
    /// interessa aqui é a dispersão, então a escala é a faixa das medições com
    /// uma folga de 20 % de cada lado. Quem quiser o valor absoluto lê o número
    /// ao lado, que é maior que o gráfico.
    /// </remarks>
    public IReadOnlyList<Barra> Barras
    {
        get
        {
            if (_medicoes.Count == 0) return Array.Empty<Barra>();

            var (baixo, alto) = Escala();

            return _medicoes
                .Select(m => new Barra(
                    Math.Clamp((m.ForcaN - baixo) / (alto - baixo), 0.02, 1) * ALTURA_GRAFICO))
                .ToArray();
        }
    }

    /// <summary>Onde a linha da média cruza o gráfico, medida do topo.</summary>
    public double LinhaMediaPx
    {
        get
        {
            if (_medicoes.Count == 0) return ALTURA_GRAFICO / 2;

            var (baixo, alto) = Escala();
            var fracao = Math.Clamp((Media - baixo) / (alto - baixo), 0, 1);

            return (1 - fracao) * ALTURA_GRAFICO;
        }
    }

    private (double baixo, double alto) Escala()
    {
        var folga = Math.Max((Maior - Menor) * 0.2, 0.01);
        return (Menor - folga, Maior + folga);
    }
}

/// <summary>
/// Um ensaio completo: identificação, amostras e o resultado.
/// </summary>
public sealed partial class Ensaio : ObservableObject
{
    public Ensaio(string os, string operador, string modelo, string tipo, Ajustes ajustes)
        : this(os, operador, modelo, tipo, DateTime.Now,
               ajustes.MedicoesPorAmostra, ajustes.TempoLeituraS, ajustes.TotalAmostras,
               ajustes.ForaDaNorma, ajustes.SemTravas)
    {
    }

    /// <summary>
    /// Reconstrói um ensaio com parâmetros explícitos.
    /// </summary>
    /// <remarks>
    /// É o caminho de volta de um ensaio retomado em outro dia. Os parâmetros
    /// vêm do arquivo, e não dos ajustes de hoje: se alguém mudou as medições
    /// por amostra entre um dia e outro, as amostras que faltam têm de seguir o
    /// procedimento das que já foram feitas, senão o ensaio mistura dois
    /// procedimentos e nenhum dos dois vale.
    /// </remarks>
    public Ensaio(string os, string operador, string modelo, string tipo, DateTime iniciado,
                  int medicoesPorAmostra, int tempoLeituraS, int totalAmostras,
                  bool foraDaNorma, bool semTravas)
    {
        Os       = os;
        Operador = operador;
        Modelo   = modelo;
        Tipo     = tipo;
        Iniciado = iniciado;

        MedicoesPorAmostra = medicoesPorAmostra;
        TempoLeituraS      = tempoLeituraS;
        TotalAmostras      = totalAmostras;
        ForaDaNorma        = foraDaNorma;
        SemTravas          = semTravas;
    }

    public string   Os       { get; }
    public string   Operador { get; }
    public string   Modelo   { get; }
    public string   Tipo     { get; }
    public DateTime Iniciado { get; }

    // Cópia dos parâmetros no instante em que o ensaio começou. Mexer nos
    // ajustes no meio do ensaio não pode mudar o que já foi medido, e o arquivo
    // tem de registrar sob que procedimento cada medição foi tomada.
    public int  MedicoesPorAmostra { get; }
    public int  TempoLeituraS      { get; }
    public int  TotalAmostras      { get; }
    public bool ForaDaNorma        { get; }

    /// <summary>O ensaio correu com as travas desligadas.</summary>
    /// <remarks>
    /// Vai para o arquivo porque daqui a seis meses ninguém vai lembrar que
    /// aquele dia era de teste. Sem isso, uma planilha de medições tomadas com
    /// a célula descalibrada e o ambiente fora da faixa seria indistinguível de
    /// um ensaio bom.
    ///
    /// Só liga, nunca desliga. Um ensaio retomado em outro dia pode ter metade
    /// das amostras com travas e metade sem, e basta uma medição sem travas
    /// para o ensaio inteiro não poder ser apresentado como ensaio bom.
    /// </remarks>
    public bool SemTravas          { get; private set; }

    /// <summary>Registra que uma medição deste ensaio foi tomada sem travas.</summary>
    public void MarcarSemTravas() => SemTravas = true;

    public ObservableCollection<Amostra> Amostras { get; } = new();

    /// <summary>Média das médias das amostras fechadas.</summary>
    public double Media => Amostras.Count > 0 ? Amostras.Average(a => a.Media) : 0;

    /// <summary>Dispersão entre amostras, que é outra coisa que a de dentro delas.</summary>
    public double DesvioEntreAmostras
    {
        get
        {
            if (Amostras.Count < 2) return 0;

            var m = Amostras.Select(a => a.Media).ToArray();
            var media = m.Average();

            return Math.Sqrt(m.Sum(v => (v - media) * (v - media)) / (m.Length - 1));
        }
    }

    public int TotalMedicoes => Amostras.Sum(a => a.Registradas);

    /// <summary>Amostras com todas as medições feitas.</summary>
    /// <remarks>
    /// Só estas valem. Uma amostra interrompida no meio não é meia amostra, é
    /// amostra nenhuma: a norma pede as medições seguidas, com o mesmo protetor
    /// montado, e retomar da sexta medição no dia seguinte mediria outra coisa.
    /// </remarks>
    public IEnumerable<Amostra> Fechadas =>
        Amostras.Where(a => a.Registradas >= MedicoesPorAmostra);

    public int AmostrasFechadas => Fechadas.Count();

    public Amostra Abrir(int numero)
    {
        var a = new Amostra(numero);
        Amostras.Add(a);
        return a;
    }

    // ----- Saída -----------------------------------------------------------

    /// <summary>
    /// Nome do arquivo, sem a extensão.
    /// </summary>
    public string NomeArquivo
    {
        get
        {
            var bruto = $"{Os}_{Modelo}_{Iniciado:yyyy-MM-dd_HHmm}";

            foreach (var c in Path.GetInvalidFileNameChars())
                bruto = bruto.Replace(c, '-');

            return bruto.Replace(' ', '-');
        }
    }

    /// <summary>
    /// O ensaio em formato longo: uma linha por medição.
    /// </summary>
    /// <remarks>
    /// Uma linha por medição, com a identificação repetida em cada uma. Parece
    /// desperdício e é o contrário: é o formato que uma tabela dinâmica agrupa
    /// de qualquer maneira que se precise depois, sem reescrever o arquivo. O
    /// formato largo — uma coluna por medição — obriga a decidir hoje como os
    /// dados serão lidos no ano que vem.
    ///
    /// Separador ponto e vírgula e vírgula decimal: é o que o Excel em
    /// português abre com um duplo clique, sem assistente de importação.
    /// </remarks>
    public string ParaCsv()
    {
        // Cultura fixa em vez da do sistema: um ensaio gravado num PC em
        // inglês e aberto em outro em português não pode trocar o separador.
        var pt = CultureInfo.GetCultureInfo("pt-BR");
        var s  = new StringBuilder();

        s.AppendLine(string.Join(';',
            "ordem_servico", "operador", "modelo", "tipo",
            "amostra", "medicao", "instante",
            "forca_n", "temperatura_c", "umidade_pct",
            "medicoes_por_amostra", "tempo_leitura_s", "total_amostras",
            "conforme_norma", "travas_desligadas"));

        foreach (var a in Amostras)
        {
            foreach (var m in a.Medicoes)
            {
                s.AppendLine(string.Join(';',
                    Campo(Os), Campo(Operador), Campo(Modelo), Campo(Tipo),
                    a.Numero.ToString(pt),
                    m.Numero.ToString(pt),
                    m.Instante.ToString("yyyy-MM-dd HH:mm:ss", pt),
                    m.ForcaN.ToString("0.000", pt),
                    m.TemperaturaC.ToString("0.0", pt),
                    m.UmidadePct.ToString("0.0", pt),
                    MedicoesPorAmostra.ToString(pt),
                    TempoLeituraS.ToString(pt),
                    TotalAmostras.ToString(pt),
                    ForaDaNorma ? "nao" : "sim",
                    SemTravas   ? "sim" : "nao"));
            }
        }

        return s.ToString();
    }

    /// <summary>
    /// Protege um campo de texto do separador.
    /// </summary>
    /// <remarks>
    /// Um modelo de protetor com ponto e vírgula no nome deslocaria todas as
    /// colunas seguintes, e o arquivo abriria sem erro nenhum — só errado.
    /// </remarks>
    private static string Campo(string valor)
    {
        if (valor.IndexOfAny(new[] { ';', '"', '\n', '\r' }) < 0) return valor;

        return '"' + valor.Replace("\"", "\"\"") + '"';
    }

    /// <summary>
    /// Grava o ensaio na pasta indicada.
    /// </summary>
    /// <remarks>
    /// Com a pasta de rede indisponível, grava ao lado do executável em vez de
    /// perder o ensaio, e devolve onde gravou. Um ensaio custa uma hora de
    /// bancada; não dá para descartá-lo porque o servidor caiu.
    /// </remarks>
    /// <returns>O caminho gravado, e a falha se houve desvio de pasta.</returns>
    public (string caminho, string? aviso) Gravar(string pastaPreferida)
    {
        var alvo = string.IsNullOrWhiteSpace(pastaPreferida)
            ? AppContext.BaseDirectory
            : pastaPreferida;

        try
        {
            Directory.CreateDirectory(alvo);
            var caminho = Path.Combine(alvo, NomeArquivo + ".csv");

            File.WriteAllText(caminho, ParaCsv(), new UTF8Encoding(true));
            return (caminho, null);
        }
        catch (Exception ex)
        {
            var reserva = Path.Combine(AppContext.BaseDirectory, NomeArquivo + ".csv");

            try
            {
                File.WriteAllText(reserva, ParaCsv(), new UTF8Encoding(true));
                return (reserva, $"A pasta {alvo} não aceitou o arquivo ({ex.Message}).");
            }
            catch (Exception tambem)
            {
                // Falhando as duas, o ensaio ainda não está perdido: ele
                // continua na tela e o operador pode apontar outra pasta. O que
                // não pode é o programa fechar e levar uma hora de bancada
                // embora.
                return ("", $"Não foi possível gravar nem em {alvo} ({ex.Message}) "
                          + $"nem ao lado do programa ({tambem.Message}). "
                          + $"Escolha outra pasta em Ajustes e salve de novo.");
            }
        }
    }
}
