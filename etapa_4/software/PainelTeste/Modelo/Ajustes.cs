using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PainelTeste.Modelo;

/// <summary>
/// Parâmetros da bancada e do ensaio, gravados em disco.
/// </summary>
/// <remarks>
/// Divide-se claramente do que é gravado na placa. Na placa fica o que é
/// propriedade do equipamento e precisa sobreviver a regravar o firmware:
/// calibração da célula, sentido de avanço, posições de trabalho, correntes e
/// limiar. Aqui fica o que é escolha de quem opera: quantas medições, quanto
/// tempo, a que velocidade, onde salvar o arquivo.
///
/// A escala de passos por milímetro não mora aqui: é constante do firmware e
/// chega no ping. <see cref="PassosPorMm"/> é só a cópia usada para converter.
///
/// Nada do que a telemetria escreve aparece nesta classe, então estas
/// propriedades podem ser ligadas direto a campos de entrada.
/// </remarks>
public sealed partial class Ajustes : ObservableObject
{
    // O mecanismo saiu daqui.
    //
    // Passos por volta, microstep e avanco do fuso sao constantes de
    // compilacao no firmware agora, e a escala resultante chega ao painel na
    // resposta ao ping. Enquanto moravam nesta tela havia dois lugares com o
    // mesmo numero, e nada garantindo que concordassem — um desacordo de fator
    // quatro entre eles nao apareceria na tela, so na bancada.

    // ----- Procedimento do ensaio ------------------------------------------
    //
    // Os três valores saem da EN 13819-1. Mudar qualquer um tira o ensaio do
    // procedimento normalizado, e isso vai anotado no arquivo de saída.

    /// <summary>Medições por amostra. A norma pede doze.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ForaDaNorma))]
    [NotifyPropertyChangedFor(nameof(MedicoesForaDaNorma))]
    private int _medicoesPorAmostra = 12;

    /// <summary>Instante da leitura após a liberação, em segundos. A norma pede 120 ± 5.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ForaDaNorma))]
    [NotifyPropertyChangedFor(nameof(LeituraForaDaNorma))]
    private int _tempoLeituraS = 120;

    /// <summary>Amostras do mesmo modelo no ensaio.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ForaDaNorma))]
    [NotifyPropertyChangedFor(nameof(AmostrasForaDaNorma))]
    private int _totalAmostras = 5;

    // Um por campo, para a tela marcar o campo que saiu, e não o painel.
    [JsonIgnore] public bool MedicoesForaDaNorma => MedicoesPorAmostra != 12;
    [JsonIgnore] public bool LeituraForaDaNorma  => TempoLeituraS is < 115 or > 125;
    [JsonIgnore] public bool AmostrasForaDaNorma => TotalAmostras != 5;

    /// <summary>
    /// Algum parâmetro do procedimento saiu do que a norma determina.
    /// </summary>
    /// <remarks>
    /// Não impede o ensaio: há motivo legítimo para ensaiar fora da norma, como
    /// conferir repetibilidade com três medições em vez de doze. O que não pode
    /// é um ensaio desses sair indistinguível de um normalizado, então a
    /// condição aparece na tela e é registrada no arquivo.
    /// </remarks>
    [JsonIgnore]
    public bool ForaDaNorma => MedicoesForaDaNorma || LeituraForaDaNorma || AmostrasForaDaNorma;

    /// <summary>
    /// Escala do mecanismo, em passos por milímetro.
    /// </summary>
    /// <remarks>
    /// Cópia do valor que a placa informa no ping, guardada aqui só para
    /// converter as velocidades que o operador digita em mm/s. A verdade
    /// continua sendo a da placa: isto é preenchido por ela, nunca editado.
    /// </remarks>
    [JsonIgnore]
    public double PassosPorMm { get; set; } = 1600;

    [JsonIgnore]
    public int VelocidadeEnsaioSps =>
        Math.Max(1, (int)Math.Round(VelocidadeEnsaioMms * PassosPorMm));

    [JsonIgnore]
    public int VelocidadeReferenciaSps =>
        Math.Max(1, (int)Math.Round(VelocidadeReferenciaMms * PassosPorMm));

    // ----- Modo de teste ---------------------------------------------------

    /// <summary>
    /// Derruba todas as travas que impedem o ensaio de começar.
    /// </summary>
    /// <remarks>
    /// Durante o desenvolvimento, exigir ambiente dentro da faixa e célula
    /// calibrada para mover o motor atrapalha mais do que protege: quem está
    /// testando precisa justamente das condições fora do normal.
    ///
    /// O preço é que a medição deixa de valer, e isso não pode depender de o
    /// operador lembrar. Por isso o modo aparece como desvio em todas as telas
    /// enquanto está ligado, e vai gravado em cada linha do arquivo de saída —
    /// um ensaio tomado assim não pode ser confundido com um ensaio válido
    /// depois, quando ninguém mais lembrar por que aquele dia foi diferente.
    ///
    /// Fica gravado no disco de propósito: quem está depurando reabre o
    /// programa dezenas de vezes por dia, e perder o modo a cada abertura faria
    /// com que ele fosse religado no automático, sem ninguém mais ler o aviso.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoTravas))]
    private bool _semTravas;

    [JsonIgnore]
    public string TextoTravas => SemTravas
        ? "desligadas: as medições não valem como ensaio"
        : "ligadas";

    // ----- Movimento durante o ensaio --------------------------------------
    //
    // O motor não define a distância de ensaio: ela é ajustada à mão no
    // equipamento conforme o tipo de protetor. O que o motor faz é afastar a
    // concha do prato e devolvê-la, para simular colocar e tirar o protetor
    // entre uma medição e a seguinte.

    // As duas posicoes de trabalho sairam daqui.
    //
    // Vivem na memoria da placa, como a calibracao da celula, porque sao
    // medidas da estrutura: mudam se a bancada for desmontada, e nao de um
    // protetor para outro. O painel le as duas da telemetria e as escreve com
    // o comando de posicoes.

    /// <summary>
    /// Velocidade do deslocamento do ensaio, em milímetros por segundo.
    /// </summary>
    /// <remarks>
    /// Em mm/s, e não em passos por segundo, pela mesma razão que as posições:
    /// é a unidade em que a bancada é medida. Misturar as duas na mesma tela
    /// obriga o operador a converter de cabeça, e foi assim que uma velocidade
    /// de 0,5 mm/s passou por rápida.
    ///
    /// O teto do mecanismo é 2,5 mm/s — 4000 passos por segundo.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VelocidadeEnsaioSps))]
    private double _velocidadeEnsaioMms = 1.5;

    /// <summary>
    /// Velocidade da busca do batente, em milímetros por segundo.
    /// </summary>
    /// <remarks>
    /// Separada da de ensaio de propósito: a carga do StallGuard depende da
    /// velocidade, então o limiar medido só vale para a velocidade em que foi
    /// medido. Mexer aqui obriga a remedir o limiar.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VelocidadeReferenciaSps))]
    private double _velocidadeReferenciaMms = 0.375;

    /// <summary>Parada em cada extremo do deslocamento, em milissegundos.</summary>
    [ObservableProperty] private int _pausaCicloMs = 500;

    // As correntes e o limiar sairam daqui.
    //
    // Sao propriedades deste motor e deste mecanismo, e a placa as guarda junto
    // das posicoes. O painel oferece a escolha e a placa confirma o valor
    // adotado — como ja era com a corrente na tela de bancada.

    // ----- Referenciamento -------------------------------------------------

    /// <summary>O batente do motor fica no sentido de recuo.</summary>
    /// <remarks>
    /// Para que lado o eixo anda com deslocamento positivo depende de como as
    /// bobinas chegam ao driver, e isso e corrigido na placa pelo sentido de
    /// avanco. Este ajuste diz apenas de que lado procurar o batente.
    ///
    /// Nao tem controle na tela: a origem e o batente do corpo do motor, e as
    /// posicoes de trabalho crescem dali em direcao ao prato. Procurar do
    /// outro lado seria empurrar o prato e a celula.
    /// </remarks>
    [ObservableProperty] private bool _batenteNoRecuo = true;

    /// <summary>
    /// Manda a placa procurar o batente e marcar a origem.
    /// </summary>
    /// <remarks>
    /// O unico caminho para o referenciamento, usado pelo botao da tela de
    /// ajustes e pelos preparativos do ensaio. Eram duas chamadas escritas a
    /// parte, e a do ensaio mandava o sentido do prato fixo, o contrario do
    /// botao. Com uma so, os dois lados nao tem como discordar de novo.
    /// </remarks>
    public void Referenciar(Protocol.LinkSerial link) =>
        link.Referenciar(BatenteNoRecuo ? -1 : 1,
                         VelocidadeReferenciaSps,
                         Protocol.LinkSerial.RECUO_PADRAO);

    // ----- Calibração da célula --------------------------------------------

    /// <summary>Massa de referência usada na calibração, em gramas.</summary>
    [ObservableProperty] private double _massaReferencia = 500;

    // ----- Saída dos dados -------------------------------------------------

    /// <summary>
    /// Pasta em que os ensaios são gravados.
    /// </summary>
    /// <remarks>
    /// Costuma ser uma pasta de rede. Indisponível no momento de salvar, o
    /// programa não perde o ensaio: grava ao lado do executável e avisa.
    /// </remarks>
    [ObservableProperty] private string _pastaSaida = "";

    // ----- Persistência ----------------------------------------------------

    private static readonly JsonSerializerOptions Formato = new()
    {
        WriteIndented = true,
    };

    /// <summary>Onde o arquivo de ajustes fica.</summary>
    public static string Caminho => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DEFA", "ajustes.json");

    /// <summary>
    /// Lê os ajustes do disco, ou devolve os padrões.
    /// </summary>
    /// <remarks>
    /// Arquivo corrompido ou de uma versão anterior não derruba o programa: os
    /// padrões servem, e o operador reconfigura. Perder o ajuste é um
    /// aborrecimento; não abrir é parar a bancada.
    /// </remarks>
    public static Ajustes Carregar()
    {
        try
        {
            if (File.Exists(Caminho))
            {
                var lido = JsonSerializer.Deserialize<Ajustes>(File.ReadAllText(Caminho));
                if (lido != null) return lido;
            }
        }
        catch (Exception) { /* padrões servem */ }

        return new Ajustes();
    }

    /// <summary>Grava os ajustes. Devolve a falha, ou nulo em caso de sucesso.</summary>
    public string? Gravar()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Caminho)!);
            File.WriteAllText(Caminho, JsonSerializer.Serialize(this, Formato));
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Copia os valores de outro conjunto, campo a campo.</summary>
    /// <remarks>
    /// Usado para descartar edições: a tela de ajustes edita este objeto
    /// diretamente, então desfazer é recarregar do disco por cima.
    /// </remarks>
    public void CopiarDe(Ajustes outro)
    {
        MedicoesPorAmostra   = outro.MedicoesPorAmostra;
        TempoLeituraS        = outro.TempoLeituraS;
        TotalAmostras        = outro.TotalAmostras;
        VelocidadeEnsaioMms     = outro.VelocidadeEnsaioMms;
        VelocidadeReferenciaMms = outro.VelocidadeReferenciaMms;
        PausaCicloMs         = outro.PausaCicloMs;
        BatenteNoRecuo       = outro.BatenteNoRecuo;
        MassaReferencia      = outro.MassaReferencia;
        PastaSaida           = outro.PastaSaida;
        SemTravas            = outro.SemTravas;
    }
}
