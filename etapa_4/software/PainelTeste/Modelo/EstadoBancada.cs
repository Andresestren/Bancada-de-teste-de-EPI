using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using PainelTeste.Protocol;

namespace PainelTeste.Modelo;

/// <summary>
/// O que a placa reporta, em um só lugar.
/// </summary>
/// <remarks>
/// As três telas mostram partes do mesmo estado: a de operação olha força,
/// posição e ambiente; a de bancada olha tudo; a de ajustes olha calibração e
/// curso. Com o estado em uma classe só, a telemetria é aplicada uma vez e as
/// três telas enxergam o mesmo instante.
///
/// Aqui não entra nada que o operador digite ou arraste. Essa separação é a
/// regra que custou mais caro neste projeto: propriedade ligada a um controle
/// de entrada e também escrita pela telemetria tem dois donos, e perde sempre
/// para o último pacote que chegar. Entrada do operador vive nos ViewModels;
/// estado da placa vive aqui.
/// </remarks>
public sealed partial class EstadoBancada : ObservableObject
{
    // ----- Medidores da faixa de estado ------------------------------------
    //
    // As escalas são o alcance do instrumento; as faixas, o que a norma ou o
    // mecanismo aceitam. Temperatura e umidade saem da EN 13819-1 (22 ± 5 °C,
    // umidade até 85 %). A força vai até os 40 N do ensaio, com a trilha
    // seguindo até 60 para a leitura ainda aparecer se passar. O curso do eixo
    // é redefinido pelos ajustes assim que o fim é marcado na bancada.

    public Medidor MedidorForca { get; } =
        new("FORÇA", "N", "N2", 0, 60, 0, 40);

    /// <summary>
    /// Posição do eixo, contada da origem, em milímetros.
    /// </summary>
    /// <remarks>
    /// A faixa aceitável vai de zero à posição de medição, que é o limite de
    /// curso — além dela o eixo iria contra o prato.
    /// </remarks>
    public Medidor MedidorPosicao { get; } =
        new("POSIÇÃO DO EIXO", "mm", "N2", 0, 50, 0, 50);

    public Medidor MedidorTemperatura { get; } =
        new("TEMPERATURA", "°C", "N1", 10, 35, 17, 27);

    public Medidor MedidorUmidade { get; } =
        new("UMIDADE", "%", "N0", 0, 100, 0, 85);

    /// <summary>
    /// Os quatro medidores em ordem de leitura.
    /// </summary>
    /// <remarks>
    /// Existe para a faixa de estado ser desenhada por um molde só. Quatro
    /// blocos copiados no XAML divergem na primeira correção que alguém faz em
    /// três deles.
    /// </remarks>
    public IReadOnlyList<Medidor> Medidores { get; }

    public EstadoBancada()
    {
        Medidores = new[]
        {
            // A ordem é a do cabeçalho: a medição primeiro, as condições do
            // ensaio em seguida, e a posição do eixo por último.
            MedidorForca, MedidorTemperatura, MedidorUmidade, MedidorPosicao,
        };
    }

    // ----- Conexão e identificação -----------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EscalaSuspeita))]
    [NotifyPropertyChangedFor(nameof(TextoMicrostep))]
    [NotifyPropertyChangedFor(nameof(EixoConfiavel))]
    [NotifyPropertyChangedFor(nameof(BancadaPreparada))]
    [NotifyPropertyChangedFor(nameof(DriverSemResposta))]
    private bool _conectado;
    [ObservableProperty] private string _versaoFirmware = "—";

    /// <summary>A porta em que a placa foi achada, ou um traço.</summary>
    /// <remarks>
    /// Não vem da placa, mas mora aqui junto de <see cref="Conectado"/>: é a
    /// resposta a "onde ela está", que a tela de bancada mostra ao lado da
    /// versão do firmware.
    /// </remarks>
    [ObservableProperty] private string _porta = "—";
    [ObservableProperty] private string _escalaTexto    = "—";

    /// <summary>
    /// Pacotes que a placa deixou de montar por não conseguir ler o estado.
    /// </summary>
    /// <remarks>
    /// Existe porque a placa já teve o defeito oposto: quando não conseguia ler
    /// o estado, enviava um pacote zerado em vez de não enviar nada, e a
    /// interface piscava zeros em tensão, contagens e posição. Agora ela pula o
    /// envio e conta, e este número é a evidência de que não voltou.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HaPacotesPulados))]
    [NotifyPropertyChangedFor(nameof(TextoPulados))]
    private long _pacotesPulados;

    public bool HaPacotesPulados => PacotesPulados > 0;

    public string TextoPulados => $"{PacotesPulados} pacote(s) perdido(s) na placa";

    // ----- Energia ---------------------------------------------------------

    [ObservableProperty] private double _tensao24;
    [ObservableProperty] private double _potencia24;

    [ObservableProperty] private double _tensao5;
    [ObservableProperty] private double _potencia5;

    /// <summary>Corrente do barramento de 24 V, em miliamperes.</summary>
    /// <remarks>
    /// O sufixo Ma não é enfeite. A corrente é a única grandeza deste projeto
    /// que aparece em duas unidades — a do motor sempre foi em mA, a dos
    /// barramentos vinha em A — e foi exatamente essa ambiguidade que fez a
    /// tela mostrar "0 mA" com 14 mA passando pelo shunt.
    /// </remarks>
    [ObservableProperty] private double _corrente24Ma;

    /// <summary>Corrente do barramento de 5 V, em miliamperes.</summary>
    [ObservableProperty] private double _corrente5Ma;

    // ----- Pico de corrente da janela --------------------------------------
    //
    // O maior valor desde o envio anterior, e não a leitura do instante. Um
    // pico sob carga dura milissegundos, e uma leitura por segundo passaria
    // ao lado dele.
    //
    // Havia também a faixa de tensão do segundo, mínimo e máximo. Saiu: ninguém
    // olhava, e cada barramento ganhava uma linha a mais por nada.

    [ObservableProperty] private double _corrente24Max;
    [ObservableProperty] private double _corrente5Max;

    // ----- Tara em andamento -----------------------------------------------

    /// <summary>A placa está promediando um novo zero da célula.</summary>
    [ObservableProperty] private bool _tarando;

    /// <summary>Andamento da tara, de 0 a 100.</summary>
    [ObservableProperty] private int _taraProgresso;

    // ----- Célula de carga -------------------------------------------------

    [ObservableProperty] private double _massa;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoForca))]
    private double _forca;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoCalibracao))]
    private bool _calibrada;

    public string TextoCalibracao => Calibrada ? "calibrada" : "sem calibração";

    public string TextoForca => Forca.ToString("N2");

    [ObservableProperty] private double _peso;
    [ObservableProperty] private double _pesoBruto;
    [ObservableProperty] private long   _conversoes;
    [ObservableProperty] private long   _descartadas;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoSaturado))]
    private bool _saturado;

    public string TextoSaturado => Saturado ? "sim — a leitura não vale" : "não";

    // ----- Ambiente --------------------------------------------------------

    [ObservableProperty] private double _temperatura;
    [ObservableProperty] private double _umidade;
    [ObservableProperty] private double _pressao;

    // ----- Botões de ação --------------------------------------------------

    [ObservableProperty] private bool _b1;
    [ObservableProperty] private bool _b2;
    [ObservableProperty] private bool _b3;
    [ObservableProperty] private bool _b4;

    [ObservableProperty] private int _contagemB1;
    [ObservableProperty] private int _contagemB2;
    [ObservableProperty] private int _contagemB3;
    [ObservableProperty] private int _contagemB4;

    // ----- Driver do motor -------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoDriver))]
    [NotifyPropertyChangedFor(nameof(DriverSemResposta))]
    private bool _driverOk;

    /// <summary>Desvio: a placa responde e o driver não. Sem placa não é desvio dele.</summary>
    public bool DriverSemResposta => Conectado && !DriverOk;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HaFalhaDriver))]
    [NotifyPropertyChangedFor(nameof(TextoFalhaDriver))]
    private string _falhaDriver = "";

    public bool HaFalhaDriver => FalhaDriver.Length > 0;

    /// <summary>A falha travada no chip, numa linha que existe sempre.</summary>
    /// <remarks>
    /// Era um quadro que aparecia só com falha, e empurrava o painel para baixo
    /// quando aparecia. Agora é uma linha fixa, e o desvio é a cor do valor.
    /// </remarks>
    public string TextoFalhaDriver => HaFalhaDriver ? FalhaDriver : "nenhuma";

    public string TextoDriver => DriverOk ? "driver respondendo" : "driver sem resposta";

    // ----- Escala do eixo --------------------------------------------------
    //
    // A divisão de microstep não é detalhe de driver: é o fator que converte
    // passo em milímetro. Com 1/16 cada passo anda 0,625 µm; com 1/8 anda o
    // dobro, e toda distância sai com o dobro do valor sem nada acusar.
    //
    // A placa não manda o que pediu, manda o que o chip confirmou. Essa
    // diferença é o ponto: a escrita da configuração pode se perder na UART de
    // fio único, em silêncio, e foi o que aconteceu.

    /// <summary>Divisão de microstep que o chip confirma estar usando.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoMicrostep))]
    [NotifyPropertyChangedFor(nameof(EscalaSuspeita))]
    private int _microstep;

    /// <summary>A divisão confirmada é a que a bancada precisa.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoMicrostep))]
    [NotifyPropertyChangedFor(nameof(EscalaSuspeita))]
    [NotifyPropertyChangedFor(nameof(EixoConfiavel))]
    [NotifyPropertyChangedFor(nameof(BancadaPreparada))]
    private bool _microstepOk = true;

    /// <summary>Divisão que o firmware exige, informada no ping.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoMicrostep))]
    private int _microstepEsperado = 16;

    /// <summary>
    /// A escala do eixo não pode ser usada como verdade.
    /// </summary>
    /// <remarks>
    /// Só vale depois que a placa responde: antes de conectar, o padrão é
    /// confiar, senão a tela nasce gritando sem ter medido nada.
    /// </remarks>
    public bool EscalaSuspeita => Conectado && !MicrostepOk;

    public string TextoMicrostep => !Conectado
        ? "—"
        : MicrostepOk
            ? $"1/{Microstep} — confirmado pelo chip"
            : Microstep > 0
                ? $"1/{Microstep} em vez de 1/{MicrostepEsperado}: "
                + $"toda distância sai {(double)MicrostepEsperado / Microstep:N0}× maior"
                : "o chip não confirmou a divisão";

    /// <summary>Corrente que a placa confirma estar aplicando, em miliamperes.</summary>
    [ObservableProperty] private int _correnteAplicada = 400;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoBobinas))]
    private bool _motorEnergizado;

    /// <summary>
    /// Estado das bobinas, num texto só.
    /// </summary>
    /// <remarks>
    /// Eram dois textos, um escondendo o outro. O segundo ficava fora do estilo
    /// da linha, que pegava só o segundo elemento da grade — e "soltas" saía
    /// noutra fonte.
    /// </remarks>
    public string TextoBobinas => MotorEnergizado ? "energizadas" : "soltas";

    // ----- StallGuard ------------------------------------------------------

    /// <summary>Carga medida pelo StallGuard, de 0 a 510.</summary>
    /// <remarks>
    /// Anda ao contrário da intuição: alta com o eixo girando livre, baixa
    /// quando encosta em algo. É a queda que denuncia o batente.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LarguraCarga))]
    [NotifyPropertyChangedFor(nameof(TextoCarga))]
    private int _carga;

    /// <summary>
    /// A carga só tem sentido com o eixo girando.
    /// </summary>
    /// <remarks>
    /// Parado, o chip não tem o que medir — a força contraeletromotriz só
    /// existe com o rotor em movimento. O número que sobra é resíduo da última
    /// medição, e tomá-lo por leitura leva a ajustar o limiar por um valor sem
    /// significado.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LarguraCarga))]
    [NotifyPropertyChangedFor(nameof(TextoCarga))]
    private bool _cargaValida;

    public string TextoCarga => CargaValida ? $"{Carga}" : "— só mede girando";

    public double LarguraCarga => CargaValida
        ? System.Math.Clamp(Carga / 510.0, 0, 1) * Medidor.LARGURA
        : 0;

    /// <summary>Quadros descartados por erro de verificação na UART.</summary>
    [ObservableProperty] private long _errosLeitura;

    /// <summary>Limiar gravado na placa. O disparo ocorre abaixo do dobro.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PosicaoDisparo))]
    [NotifyPropertyChangedFor(nameof(DisparoPlaca))]
    [NotifyPropertyChangedFor(nameof(LimiarImpossivel))]
    [NotifyPropertyChangedFor(nameof(TextoLimiarImpossivel))]
    [NotifyPropertyChangedFor(nameof(TextoFolga))]
    private int _cargaLimiar = 25;

    /// <summary>
    /// Carga com o eixo livre, medida no último armamento da detecção.
    /// </summary>
    /// <remarks>
    /// A referência que faltava na tela. Sem ela o limiar é um número solto, e
    /// não havia como perceber que ele estava alto demais para esta bancada.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PosicaoCargaLivre))]
    [NotifyPropertyChangedFor(nameof(LimiarImpossivel))]
    [NotifyPropertyChangedFor(nameof(TextoLimiarImpossivel))]
    [NotifyPropertyChangedFor(nameof(TemCargaLivre))]
    [NotifyPropertyChangedFor(nameof(TextoCargaRepouso))]
    [NotifyPropertyChangedFor(nameof(TextoFolga))]
    private int _cargaLivre;

    public bool TemCargaLivre => CargaLivre > 0;

    public double PosicaoDisparo =>
        System.Math.Clamp(CargaLimiar * 2 / 510.0, 0, 1) * Medidor.LARGURA;

    public double PosicaoCargaLivre =>
        System.Math.Clamp(CargaLivre / 510.0, 0, 1) * Medidor.LARGURA;

    /// <summary>
    /// O ponto de disparo está acima da carga de repouso.
    /// </summary>
    /// <remarks>
    /// Nessa condição o chip vê o eixo como travado desde o primeiro instante,
    /// e o referenciamento "encontra o batente" sem ter encostado em nada —
    /// marcando uma origem em lugar arbitrário, que é pior do que não marcar
    /// nenhuma. Era o que acontecia com o limiar de fábrica nesta bancada.
    /// </remarks>
    public bool LimiarImpossivel => TemCargaLivre && CargaLimiar * 2 >= CargaLivre;

    /// <summary>Carga abaixo da qual o chip acusa batente: o dobro do limiar.</summary>
    public int DisparoPlaca => CargaLimiar * 2;

    // As frases que explicavam o limiar viraram linhas: carga agora, limiar,
    // disparo, carga de repouso e folga, cada uma com o seu número. A única
    // frase que sobrou é a do desvio, e ela vai para a faixa de aviso do
    // cabeçalho — é lá que o operador olha quando algo está errado.

    public string TextoCargaRepouso => TemCargaLivre ? $"{CargaLivre}" : "não medida";

    /// <summary>Distância entre a carga de repouso e o ponto de disparo.</summary>
    /// <remarks>
    /// Precisa ser positiva. Zero ou negativa é <see cref="LimiarImpossivel"/>,
    /// e a tela pinta o valor de desvio.
    /// </remarks>
    public string TextoFolga => TemCargaLivre ? $"{CargaLivre - DisparoPlaca}" : "—";

    public string TextoLimiarImpossivel =>
        $"O disparo ({DisparoPlaca}) está acima da carga de repouso ({CargaLivre}): "
      + $"o eixo conta como travado desde a partida. Baixe o limiar para cerca de "
      + $"{CargaLivre * 2 / 5} em Ajustes.";

    [ObservableProperty] private long _periodoPasso;

    /// <summary>Nível do pino de diagnóstico do driver, o sinal de batente.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoPinoDiag))]
    private bool _disparo;

    public string TextoPinoDiag => Disparo ? "acionado" : "em repouso";

    // ----- Rotinas da placa ------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoRotina))]
    [NotifyPropertyChangedFor(nameof(RotinaAtiva))]
    [NotifyPropertyChangedFor(nameof(Preparando))]
    private int _rotinaEstado;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoCiclos))]
    private int _ciclosFeitos;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoCiclos))]
    private int _ciclosTotal;

    public bool RotinaAtiva => RotinaEstado != 0;

    public string TextoRotina => RotinaEstado switch
    {
        0 => "parada",
        1 => "referenciando — acelerando",
        2 => "referenciando — procurando o batente",
        3 => "referenciando — afastando do batente",
        4 => "ciclando — indo ao início",
        5 => "ciclando — parada no início",
        6 => "ciclando — indo ao fim",
        7 => "ciclando — parada no fim",
        _ => "—",
    };

    /// <summary>A rotina em curso é uma das que estabelecem referência.</summary>
    /// <remarks>
    /// Serve para a tela avisar que vai levar minutos: o referenciamento no
    /// batente pode levar até trinta segundos, e sem aviso parece travamento.
    /// </remarks>
    public bool Preparando => RotinaEstado is >= 1 and <= 3;

    public string TextoCiclos => CiclosTotal > 0
        ? $"{CiclosFeitos} de {CiclosTotal}"
        : $"{CiclosFeitos}";

    // ----- Posição do eixo -------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoPosicao))]
    [NotifyPropertyChangedFor(nameof(TextoPosicaoMm))]
    private int _posicao;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoDestino))]
    private int _destinoPosicao;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoMovimento))]
    private bool _movendo;

    /// <summary>Referência perdida desde o último zero, conforme a placa.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoOrigem))]
    [NotifyPropertyChangedFor(nameof(EixoConfiavel))]
    [NotifyPropertyChangedFor(nameof(BancadaPreparada))]
    private bool _referenciaSuspeita;

    /// <summary>
    /// A origem da contagem corresponde a um ponto real do mecanismo.
    /// </summary>
    /// <remarks>
    /// Vem da placa, que é quem sabe. Ao ligar, ela conta zero passos a partir
    /// de onde o eixo estiver, e esse zero não corresponde a lugar nenhum do
    /// mecanismo.
    ///
    /// Isto já foi inferido aqui, pela posição: concluindo o referenciamento, a
    /// contagem fica exatamente em zero. A inferência funcionava enquanto o
    /// referenciamento era uma rotina sozinha, e passou a errar quando ele
    /// virou a primeira metade da sequência de preparo — ao fim dela o eixo já
    /// está longe do zero. O firmware informa desde então.
    ///
    /// É o portão do ensaio: sem origem, mandar o eixo para uma posição
    /// absoluta é apostar para que lado ele anda, e um motor já foi danificado
    /// nessa aposta.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EixoConfiavel))]
    [NotifyPropertyChangedFor(nameof(BancadaPreparada))]
    [NotifyPropertyChangedFor(nameof(TextoOrigem))]
    private bool _eixoReferenciado;

    /// <summary>A posição informada corresponde ao mecanismo.</summary>
    /// <remarks>
    /// A escala entra aqui junto com a origem, e pela mesma razão. Origem
    /// errada desloca todas as posições; escala errada multiplica todas elas.
    /// Nos dois casos o número na tela deixa de descrever o mecanismo, que é
    /// exatamente o que esta propriedade promete.
    /// </remarks>
    public bool EixoConfiavel =>
        EixoReferenciado && !ReferenciaSuspeita && !EscalaSuspeita;

    /// <summary>Sentido de avanço trocado, conforme gravado na placa.</summary>
    /// <remarks>
    /// Só a telemetria escreve aqui. A interface mostra o estado e oferece um
    /// botão que pede a troca; não existe caixa de marcar ligada a isto.
    ///
    /// A caixa que existia era um defeito: o Avalonia atualiza IsChecked antes
    /// de disparar o Command, então o comando lia o valor já invertido pelo
    /// próprio clique e pedia à placa exatamente o contrário do que o operador
    /// quis.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoSentido))]
    [NotifyPropertyChangedFor(nameof(TextoBotaoSentido))]
    private bool _sentidoInvertido;

    public string TextoSentido => SentidoInvertido ? "invertido" : "normal";

    public string TextoBotaoSentido => SentidoInvertido
        ? "Voltar ao sentido normal"
        : "Inverter o sentido do avanço";

    /// <summary>A origem, numa linha: marcada, não marcada ou perdida.</summary>
    /// <remarks>
    /// "Perdida" é desvio e a tela o pinta. Ficava num quadro à parte, que
    /// aparecia e sumia empurrando o painel.
    /// </remarks>
    public string TextoOrigem =>
        ReferenciaSuspeita ? "perdida — referencie de novo"
      : EixoReferenciado   ? "marcada"
      :                      "não marcada";

    /// <summary>Converte passos em texto de milímetros, pela escala da placa.</summary>
    private string Mm(int passos, string formato = "N2") =>
        PassosPorMm > 0 ? $"{(passos / PassosPorMm).ToString(formato)} mm" : "—";

    public string TextoPosicao   => $"{Posicao:N0}";
    public string TextoPosicaoMm => Mm(Posicao, "N3");
    public string TextoDestino   => Mm(DestinoPosicao, "N3");

    public string TextoMovimento => Movendo ? "em movimento" : "parado";

    /// <summary>Velocidade atual do eixo, em passos por segundo.</summary>
    /// <remarks>
    /// A placa mandava isto desde sempre e ninguém lia — dado morto no meio da
    /// telemetria. Aproveitei a divisão em duas cadências para ligá-lo, porque
    /// ver a rampa subir e descer é o que distingue "está indo devagar" de
    /// "está perdendo passo".
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoVelocidade))]
    private int _velocidade;

    public string TextoVelocidade => PassosPorMm > 0
        ? $"{Velocidade / PassosPorMm:N2} mm/s  ·  {Velocidade:N0} passos/s"
        : $"{Velocidade:N0} passos/s";

    // ----- Limites de curso ------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoInicioCurso))]
    [NotifyPropertyChangedFor(nameof(ProtecaoLigada))]
    [NotifyPropertyChangedFor(nameof(TextoProtecao))]
    private bool _pisoAtivo = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoInicioCurso))]
    private int _piso;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoFimCurso))]
    [NotifyPropertyChangedFor(nameof(ProtecaoLigada))]
    [NotifyPropertyChangedFor(nameof(TextoProtecao))]
    private bool _tetoAtivo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoFimCurso))]
    private int _teto;

    // ----- As duas posicoes de trabalho ------------------------------------
    //
    // A bancada tem UMA referencia de posicao: o zero, no batente da carcaca do
    // motor. Dali o ensaio acontece entre duas posicoes fixas, medidas em
    // milimetros a partir dele e digitadas uma unica vez.
    //
    // Elas vivem na memoria da placa, e nao num arquivo no PC, porque sao
    // medidas da estrutura: mudam se a bancada for desmontada, e nao de um
    // protetor para outro. Mesma razao da calibracao da celula.

    /// <summary>Onde o anteparo de deslocamento fica longe do prato, em passos da origem.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AfastadaMm))]
    [NotifyPropertyChangedFor(nameof(TextoAfastada))]
    private int _posAfastada;

    /// <summary>
    /// Onde o protetor é solto sobre o prato, em passos da origem.
    /// </summary>
    /// <remarks>
    /// É também o limite de curso. Derivar o teto daqui, em vez de marcá-lo à
    /// parte, elimina a chance de os dois números discordarem.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MedicaoMm))]
    [NotifyPropertyChangedFor(nameof(TextoMedicao))]
    private int _posMedicao;

    /// <summary>As duas posições de trabalho estão gravadas na placa.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoAfastada))]
    [NotifyPropertyChangedFor(nameof(TextoMedicao))]
    [NotifyPropertyChangedFor(nameof(BancadaPreparada))]
    private bool _posicoesOk;

    /// <summary>
    /// Escala do mecanismo, em passos por milímetro.
    /// </summary>
    /// <remarks>
    /// Vem da placa, na resposta ao ping. Lá ela é constante de compilação,
    /// consequência do motor, do microstep e do passo do fuso. Tê-la também
    /// como ajuste no PC criava dois lugares com o mesmo número, e um
    /// desacordo entre eles não apareceria na tela, só na bancada.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AfastadaMm))]
    [NotifyPropertyChangedFor(nameof(MedicaoMm))]
    [NotifyPropertyChangedFor(nameof(TextoAfastada))]
    [NotifyPropertyChangedFor(nameof(TextoMedicao))]
    [NotifyPropertyChangedFor(nameof(TextoPosicaoMm))]
    [NotifyPropertyChangedFor(nameof(TextoDestino))]
    [NotifyPropertyChangedFor(nameof(TextoVelocidade))]
    [NotifyPropertyChangedFor(nameof(TextoInicioCurso))]
    [NotifyPropertyChangedFor(nameof(TextoFimCurso))]
    private double _passosPorMm = 1600;

    /// <summary>Curso mecânico útil do fuso, em milímetros.</summary>
    [ObservableProperty] private double _cursoMm = 50;

    public double AfastadaMm => PassosPorMm > 0 ? PosAfastada / PassosPorMm : 0;
    public double MedicaoMm  => PassosPorMm > 0 ? PosMedicao  / PassosPorMm : 0;

    // Uma linha para cada posição, em vez das duas numa frase só.
    public string TextoAfastada => PosicoesOk ? Mm(PosAfastada) : "não gravada";
    public string TextoMedicao  => PosicoesOk ? Mm(PosMedicao)  : "não gravada";

    /// <summary>Corrente que a placa usa no referenciamento, em miliamperes.</summary>
    [ObservableProperty] private int _correnteReferencia = 300;

    /// <summary>
    /// A bancada tem origem e posições, e pode ensaiar.
    /// </summary>
    /// <remarks>
    /// Origem confiável não basta. Sem as duas posições de trabalho não há para
    /// onde mandar o eixo, e mandá-lo para uma posição absoluta sem elas é
    /// movimento às cegas.
    /// </remarks>
    public bool BancadaPreparada => EixoConfiavel && PosicoesOk;


    public string TextoInicioCurso => PisoAtivo ? Mm(Piso) : "livre";

    public string TextoFimCurso => TetoAtivo ? Mm(Teto) : "não marcado";

    public bool ProtecaoLigada => PisoAtivo || TetoAtivo;

    public string TextoProtecao => ProtecaoLigada ? "ligada" : "desligada";

    // ----- Aplicação da telemetria -----------------------------------------

    // Os dois métodos abaixo são chamados sempre na thread da interface, pelo
    // ViewModel que é dono da serial. Esta classe não conhece o Dispatcher de
    // propósito: assim ela pode ser exercitada em teste sem abrir janela.

    /// <summary>
    /// Aplica a telemetria rápida, cinco vezes por segundo.
    /// </summary>
    /// <remarks>
    /// Dois métodos, um por linha, e cada campo do estado é alimentado por
    /// exatamente um deles. Essa disciplina é o que impede o erro que a
    /// divisão em duas cadências torna possível: o campo que ninguém atualiza
    /// porque ficou de fora das duas listas. Ele não daria erro de compilação
    /// nem exceção — ficaria parado no valor inicial, para sempre.
    /// </remarks>
    public void AoReceberRapida(TelemetriaRapida t)
    {
        Massa    = t.Massa;
        Forca    = t.Forca;
        Saturado = t.Saturado == 1;

        Posicao        = t.Posicao;
        DestinoPosicao = t.Destino;
        Movendo        = t.Movendo != 0;
        Velocidade     = t.Velocidade;
        MotorEnergizado = t.MotorLigado != 0;

        EixoReferenciado   = t.OrigemValida != 0;
        ReferenciaSuspeita = t.Suspeita     != 0;
        PosicoesOk         = t.PosicoesOk   != 0;
        MicrostepOk        = t.MicrostepOk  != 0;

        RotinaEstado  = t.RotinaEstado;
        Tarando       = t.Tarando == 1;
        TaraProgresso = t.TaraProgresso;

        Carga        = t.Carga;
        CargaValida  = t.CargaValida != 0;
        PeriodoPasso = t.PeriodoPasso;
        Disparo      = t.Disparo != 0;

        MedidorForca.Valor = Forca;

        if (PassosPorMm > 0) MedidorPosicao.Valor = Posicao / PassosPorMm;
    }

    /// <summary>
    /// Aplica a telemetria lenta, uma vez por segundo.
    /// </summary>
    public void AoReceberLenta(TelemetriaLenta t)
    {
        PacotesPulados = t.Pulados;

        Calibrada   = t.Calibrada == 1;
        Peso        = t.Peso;
        PesoBruto   = t.PesoBruto;
        Conversoes  = t.Conversoes;
        Descartadas = t.Descartadas;

        Tensao24     = t.Tensao24;
        Corrente24Ma = t.Corrente24Ma;
        Corrente24Max = t.Corrente24Max;
        Potencia24   = t.Potencia24;

        Tensao5     = t.Tensao5;
        Corrente5Ma = t.Corrente5Ma;
        Corrente5Max = t.Corrente5Max;
        Potencia5   = t.Potencia5;

        Temperatura = t.Temperatura;
        Umidade     = t.Umidade;
        Pressao     = t.Pressao;

        DriverOk  = t.DriverOk == 1;
        Microstep = t.Microstep;

        /*
         * Bobina aberta não existe mais aqui, nem no desvio nem na tela.
         *
         * O TMC2209 detecta bobina aberta comparando corrente esperada com
         * corrente real, e isso só tem significado com o motor girando sob
         * corrente plena. Em StealthChop — que é obrigatório aqui, porque o
         * StallGuard4 só existe nesse modo — ela acusa falso mesmo girando.
         * Primeiro saiu do desvio; depois, da tela de bancada, onde aparecia
         * quase o tempo todo com o motor funcionando normalmente. A placa
         * deixou de ler o bit.
         */
        FalhaDriver = t.DriverFalha switch
        {
            0 => "",
            var f => string.Join(", ", new[]
            {
                (f & 1) != 0 ? "sobretemperatura" : null,
                (f & 2) != 0 ? "curto na saída"   : null,
            }.Where(x => x != null))
        };

        // Só a corrente que a placa confirma. A escolha do operador vive em
        // outra propriedade justamente para não ser sobrescrita daqui.
        if (t.CorrenteMa > 0) CorrenteAplicada = t.CorrenteMa;

        CorrenteReferencia = t.CorrenteReferencia;
        CargaLimiar        = t.CargaLimiar;
        CargaLivre         = t.CargaLivre;
        ErrosLeitura       = t.ErrosLeitura;

        CiclosFeitos = t.CiclosFeitos;
        CiclosTotal  = t.CiclosTotal;

        // O bit 0 corresponde a B1, o bit 1 a B2, e assim por diante
        B1 = (t.Botoes & 1) != 0;
        B2 = (t.Botoes & 2) != 0;
        B3 = (t.Botoes & 4) != 0;
        B4 = (t.Botoes & 8) != 0;

        if (t.ContagemBotoes is { Length: 4 })
        {
            ContagemB1 = t.ContagemBotoes[0];
            ContagemB2 = t.ContagemBotoes[1];
            ContagemB3 = t.ContagemBotoes[2];
            ContagemB4 = t.ContagemBotoes[3];
        }

        SentidoInvertido = t.Invertido != 0;
        PisoAtivo        = t.PisoAtivo != 0;
        Piso             = t.Piso;
        TetoAtivo        = t.TetoAtivo != 0;
        Teto             = t.Teto;

        PosAfastada = t.PosAfastada;
        PosMedicao  = t.PosMedicao;

        MedidorTemperatura.Valor = Temperatura;
        MedidorUmidade.Valor     = Umidade;
    }

    /// <summary>
    /// Volta o estado ao que se sabe de uma placa ausente.
    /// </summary>
    /// <remarks>
    /// Chamado ao desconectar. Sem isto, a tela continuaria mostrando a última
    /// leitura como se fosse atual, que é a pior forma de dado errado: parece
    /// certo.
    /// </remarks>
    public void Esquecer()
    {
        VersaoFirmware    = "—";
        EixoReferenciado  = false;
        Movendo           = false;
        RotinaEstado      = 0;
        MotorEnergizado   = false;
        DriverOk          = false;
        CargaValida       = false;
    }
}
