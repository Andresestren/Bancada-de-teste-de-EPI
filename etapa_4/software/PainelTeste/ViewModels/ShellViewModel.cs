using System;
using System.ComponentModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PainelTeste.Modelo;
using PainelTeste.Protocol;

namespace PainelTeste.ViewModels;

/// <summary>
/// A casca do programa: conexão, navegação e o aviso de desvio.
/// </summary>
/// <remarks>
/// É o único lugar que fala com a serial. As três telas recebem o enlace e o
/// estado já prontos, e nenhuma delas assina eventos de comunicação — assim há
/// um ponto só onde a telemetria entra e um ponto só onde a thread da leitura
/// cruza para a thread da interface.
///
/// A divisão em três telas não é arranjo de tela: é hierarquia de exibição, no
/// sentido da ANSI/ISA-101. A de operação mostra o que o ensaio precisa e nada
/// mais; a de bancada mostra tudo que a placa reporta, para quando algo não
/// bate; a de ajustes mostra o que se configura fora da operação. Quem opera
/// todo dia fica na primeira.
/// </remarks>
public partial class ShellViewModel : ObservableObject
{
    private readonly LinkSerial _link = new();

    /// <summary>Acha a placa sozinha e mantém a conexão de pé.</summary>
    private readonly ConexaoAutomatica _auto;

    public EstadoBancada Estado     { get; } = new();
    public Ajustes       Parametros { get; }

    public OperacaoViewModel Operacao { get; }
    public BancadaViewModel  Bancada  { get; }
    public AjustesViewModel  Config   { get; }

    // ----- Navegação -------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NaOperacao))]
    [NotifyPropertyChangedFor(nameof(NaBancada))]
    [NotifyPropertyChangedFor(nameof(NosAjustes))]
    private ObservableObject? _telaAtual;

    public bool NaOperacao => ReferenceEquals(TelaAtual, Operacao);
    public bool NaBancada  => ReferenceEquals(TelaAtual, Bancada);
    public bool NosAjustes => ReferenceEquals(TelaAtual, Config);

    [RelayCommand] private void IrParaOperacao() => TelaAtual = Operacao;
    [RelayCommand] private void IrParaBancada()  => TelaAtual = Bancada;
    [RelayCommand] private void IrParaAjustes()  => TelaAtual = Config;

    // ----- Conexão ---------------------------------------------------------

    // Sem escolha de porta e sem botão de conectar: a placa é achada sozinha
    // quando o cabo é ligado. Ver ConexaoAutomatica.

    [ObservableProperty] private string _statusTexto = "Procurando a placa";

    /// <summary>A situação da conexão, no canto do cabeçalho.</summary>
    [ObservableProperty] private string _textoConexao = "procurando a placa";

    /// <summary>
    /// Identificação resumida do que está na bancada.
    /// </summary>
    /// <remarks>
    /// Fica no cabeçalho porque a ISA-101 pede que o contexto apareça sempre no
    /// mesmo lugar: num turno com três ordens de serviço abertas, "qual é esta"
    /// não pode depender de trocar de tela.
    /// </remarks>
    public string ContextoEnsaio => Operacao.Contexto;

    // ----- Desvio ----------------------------------------------------------
    //
    // O único ponto de cor do programa. A ISA-101 reserva cor para desvio, e a
    // razão é prática: cor que aparece sempre deixa de significar algo, e
    // quando o desvio chega ninguém vê. Fora de desvio este painel fica cinza
    // como o resto da tela.

    private static readonly IBrush FundoNormal = new SolidColorBrush(Color.FromRgb(0xA8, 0xA8, 0xA8));
    private static readonly IBrush TintaNormal = new SolidColorBrush(Color.FromRgb(0x3C, 0x3C, 0x3C));
    private static readonly IBrush FundoAmbar  = new SolidColorBrush(Color.FromRgb(0xE0, 0xA5, 0x00));
    private static readonly IBrush TintaAmbar  = new SolidColorBrush(Color.FromRgb(0x24, 0x1A, 0x00));

    /// <summary>
    /// O desvio mais grave do momento, ou nada.
    /// </summary>
    /// <remarks>
    /// Um aviso por vez, e o mais grave. Empilhar todos é o caminho mais curto
    /// para o operador parar de ler a lista.
    ///
    /// A ordem não é arbitrária: primeiro o que impede operar, depois o que
    /// invalida a medição, por último o que só merece registro.
    /// </remarks>
    private (string titulo, string texto)? Desvio
    {
        get
        {
            // Antes de tudo, inclusive de "sem placa": com as travas
            // desligadas, qualquer coisa medida deixa de valer, e isso precisa
            // estar visível em todas as telas o tempo inteiro. Um modo que
            // invalida medições e só aparece onde foi ligado é um modo que se
            // esquece ligado.
            if (Parametros.SemTravas)
                return ("TRAVAS DESLIGADAS",
                        "Modo de teste: as medições não valem como ensaio. Desligue em Ajustes.");

            if (!Estado.Conectado)
                return ("SEM PLACA", _auto.Pausada
                    ? "Porta USB liberada. Para voltar, use Voltar a conectar em Bancada."
                    : "Ligue o cabo USB da bancada. A conexão é automática.");

            if (!string.IsNullOrEmpty(Estado.FalhaDriver))
                return ("FALHA NO DRIVER", Estado.FalhaDriver);

            if (!Estado.DriverOk)
                return ("DRIVER SEM RESPOSTA", "O motor não obedece — confira em Bancada");

            if (Estado.Saturado)
                return ("CÉLULA SATURADA", "A leitura está no fim de escala e não vale");

            if (!Estado.Calibrada)
                return ("CÉLULA SEM CALIBRAÇÃO", "Calibre em Ajustes antes de ensaiar");

            // Antes do aviso de referência, porque explica por que ela não se
            // estabelece: com o disparo acima da carga de repouso, a placa
            // recusa o referenciamento em vez de marcar uma origem falsa.
            if (Estado.LimiarImpossivel)
                return ("LIMIAR DO BATENTE IMPOSSÍVEL", Estado.TextoLimiarImpossivel);

            // Antes do aviso de referência, que também acende com ela: o
            // remédio é outro. Referenciar de novo não conserta uma escala que
            // o chip não confirmou. Era um quadro dentro da tela de bancada; a
            // linha do microstep ficou lá, pintada, e a instrução veio para cá.
            if (Estado.EscalaSuspeita)
                return ("ESCALA DO EIXO ERRADA",
                        "O chip não confirmou o microstep e as distâncias em mm não valem. "
                      + "Use Testar driver em Bancada; se insistir, desligue e ligue a placa.");

            // Sem referência não impede começar: o ensaio procura o fim de
            // curso sozinho ao iniciar. O aviso fica para quem olha a bancada
            // sem ensaio, e não manda mais ninguém aos ajustes.
            if (!Estado.EixoConfiavel)
                return ("EIXO SEM REFERÊNCIA", "A bancada procura o fim de curso sozinha ao iniciar o ensaio");

            if (!Estado.PosicoesOk)
                return ("POSIÇÕES NÃO DEFINIDAS",
                        "Grave a posição afastada e a de medição em Ajustes");

            if (Estado.MedidorTemperatura.ForaDaFaixa)
                return ("TEMPERATURA FORA DA FAIXA",
                        $"A norma pede 22 ± 5 °C; está em {Estado.Temperatura:N1}");

            if (Estado.MedidorUmidade.ForaDaFaixa)
                return ("UMIDADE FORA DA FAIXA",
                        $"A norma pede até 85 %; está em {Estado.Umidade:N0}");

            if (Estado.HaPacotesPulados)
                return ("PERDA DE PACOTES", Estado.TextoPulados);

            return null;
        }
    }

    public bool HaDesvio => Desvio != null;

    public string TituloDesvio => Desvio?.titulo ?? "SEM DESVIO";

    public string TextoDesvio => Desvio?.texto ?? "Ambiente e bancada dentro da faixa";

    public IBrush FundoDesvio => HaDesvio ? FundoAmbar : FundoNormal;
    public IBrush TintaDesvio => HaDesvio ? TintaAmbar : TintaNormal;

    // ----- Montagem --------------------------------------------------------

    public ShellViewModel()
    {
        Parametros = Modelo.Ajustes.Carregar();

        _auto = new ConexaoAutomatica(_link);

        // A operação não recebe o Avisar: os avisos dela ficam na própria
        // tela, e a linha de estado da janela não aparece durante o ensaio.
        Operacao = new OperacaoViewModel(_link, Estado, Parametros);
        Bancada  = new BancadaViewModel(_link, Estado, Parametros, Avisar, _auto);
        Config   = new AjustesViewModel(_link, Estado, Parametros, Avisar);

        TelaAtual = Operacao;

        _link.RapidaRecebida      += AoReceberRapida;
        _link.LentaRecebida       += AoReceberLenta;
        _link.ConfirmacaoRecebida += AoReceberConfirmacao;
        _link.ConexaoAlterada     += AoAlterarConexao;
        _link.Falha               += msg => NaInterface(() => StatusTexto = msg);

        // Qualquer mudança no estado da placa pode criar ou resolver um desvio,
        // e o desvio sai de nove propriedades diferentes. Reavaliar a cada
        // mudança é mais barato que listar as nove dependências e deixar uma de
        // fora — que é exatamente o erro que não aparece na compilação.
        Estado.PropertyChanged += AoMudarEstado;

        // Os medidores são objetos à parte, então as mudanças deles não sobem
        // pelo PropertyChanged do estado. Dois deles decidem desvio.
        Estado.MedidorTemperatura.PropertyChanged += (_, _) => ReavaliarDesvio();
        Estado.MedidorUmidade.PropertyChanged     += (_, _) => ReavaliarDesvio();

        Operacao.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OperacaoViewModel.Contexto))
                OnPropertyChanged(nameof(ContextoEnsaio));
        };

        Parametros.PropertyChanged += (_, _) =>
        {
            AplicarAjustesAosMedidores();

            // As distâncias do ensaio entram no aviso de desvio: incoerentes,
            // barram o início. Editá-las tem de atualizar o aviso na hora, ou o
            // operador corrige o número e o painel segue acusando o erro.
            ReavaliarDesvio();
        };

        AplicarAjustesAosMedidores();

        // Por último, com tudo assinado: a primeira linha da placa pode chegar
        // logo depois de a busca começar.
        _auto.SituacaoMudou += s => NaInterface(() =>
        {
            TextoConexao = s;

            // Liberar e retomar a porta mudam o texto do aviso de sem placa.
            ReavaliarDesvio();
        });

        _auto.Iniciar();
    }

    /// <summary>Solta a porta ao fechar o programa.</summary>
    public void Encerrar()
    {
        _auto.Dispose();
        _link.Dispose();
    }

    private void AoMudarEstado(object? _, PropertyChangedEventArgs e)
    {
        ReavaliarDesvio();

        if (e.PropertyName is nameof(EstadoBancada.PosicoesOk)
                           or nameof(EstadoBancada.PosMedicao)
                           or nameof(EstadoBancada.PassosPorMm)
                           or nameof(EstadoBancada.CursoMm))
            AplicarAjustesAosMedidores();

        if (e.PropertyName == nameof(EstadoBancada.RotinaEstado))
            ComentarRotina();
    }

    private int _rotinaAnterior;

    /// <summary>
    /// Narra o começo e o fim das rotinas na linha de estado.
    /// </summary>
    /// <remarks>
    /// A sequência de preparo leva minutos — até trinta segundos procurando o
    /// batente, mais a aproximação deliberadamente lenta do prato. Sem nada na
    /// tela, parece travamento, e o operador cancela no meio.
    ///
    /// Só narra o andamento. O fim não é narrado daqui: a placa manda um aviso
    /// próprio quando a rotina acaba, com o motivo, e é ele que vai para a
    /// linha de estado. Antes esta função adivinhava o desfecho pela
    /// telemetria e dizia "terminou sem estabelecer a origem" sem saber por
    /// quê.
    /// </remarks>
    private void ComentarRotina()
    {
        var era   = _rotinaAnterior;
        var agora = Estado.RotinaEstado;

        _rotinaAnterior = agora;

        if (era == agora || agora == 0) return;

        StatusTexto = Estado.TextoRotina;
    }

    private void ReavaliarDesvio()
    {
        OnPropertyChanged(nameof(HaDesvio));
        OnPropertyChanged(nameof(TituloDesvio));
        OnPropertyChanged(nameof(TextoDesvio));
        OnPropertyChanged(nameof(FundoDesvio));
        OnPropertyChanged(nameof(TintaDesvio));
    }

    /// <summary>
    /// Ajusta a faixa do medidor de posição ao curso desta bancada.
    /// </summary>
    /// <remarks>
    /// Enquanto o fim do curso não é marcado, a faixa fica nos 50 mm do fuso —
    /// o comprimento físico, que é o limite que existe de qualquer jeito.
    /// </remarks>
    private void AplicarAjustesAosMedidores()
    {
        // A faixa vai de zero à posição de medição, que é o limite de curso.
        // Sem posições gravadas, vai até o curso mecânico do fuso, que é o
        // limite que existe de qualquer jeito.
        var fim = Estado.PosicoesOk && Estado.MedicaoMm > 0
            ? Estado.MedicaoMm
            : Estado.CursoMm;

        // Faixa que colapsa some da tela, e some justamente num piscar: esta
        // função é chamada a cada mudança de posição, de escala ou de ajuste.
        // Bastaria um quadro com a escala ainda não recebida para a faixa ir a
        // zero e voltar — e o operador veria a barra piscar sem que dado algum
        // tivesse mudado. Sem número bom, mantém o que já estava desenhado.
        if (fim <= 0) return;

        Estado.MedidorPosicao.DefinirFaixa(0, fim);
    }

    // ----- Retorno da serial -----------------------------------------------

    /// <summary>
    /// Executa uma ação na thread da interface.
    /// </summary>
    /// <remarks>
    /// Os eventos do <see cref="LinkSerial"/> chegam na thread de leitura.
    /// Tocar em propriedades ligadas à interface a partir de outra thread causa
    /// falha intermitente e difícil de reproduzir. Todo retorno da serial passa
    /// por aqui.
    /// </remarks>
    private static void NaInterface(Action acao) => Dispatcher.UIThread.Post(acao);

    private void Avisar(string texto) => NaInterface(() => StatusTexto = texto);

    private void AoReceberRapida(TelemetriaRapida t, string linha) => NaInterface(() =>
    {
        Estado.AoReceberRapida(t);

        // O ensaio só avança com a linha rápida. É nela que vivem a posição e
        // as travas, que são as duas coisas de que ele depende para decidir.
        Operacao.AoChegarTelemetria();
    });

    private void AoReceberLenta(TelemetriaLenta t, string linha) => NaInterface(() =>
    {
        Estado.AoReceberLenta(t);
    });

    private void AoReceberConfirmacao(Confirmacao c) => NaInterface(() =>
    {
        switch (c.Comando)
        {
            case "ping" when c.Firmware != null:
                Estado.VersaoFirmware = $"fw {c.Firmware} · hw {c.Hardware}";
                AtualizarEscala(c);

                // A escala do mecanismo vem daqui, e não de um ajuste no PC:
                // na placa ela é constante de compilação, consequência do
                // motor, do microstep e do passo do fuso.
                if (c.PassosPorMm is { } ppm && ppm > 0)
                {
                    Estado.PassosPorMm = ppm;

                    // Os ajustes convertem mm/s em passos/s com este mesmo
                    // número. É cópia, não segunda verdade: só a placa escreve.
                    Parametros.PassosPorMm = ppm;
                }

                if (c.CursoMm is { } curso && curso > 0) Estado.CursoMm = curso;

                // A divisão que a escala pressupõe. Sem ela a tela não teria
                // como dizer por quanto a distância está errada quando o chip
                // confirma outra divisão.
                if (c.Microstep is { } ms && ms > 0) Estado.MicrostepEsperado = ms;

                Config.SincronizarComPlaca();
                return;

            case "cal":
                if (c.Ok)
                {
                    AtualizarEscala(c);
                    StatusTexto = $"Calibrada com {Parametros.MassaReferencia:N0} g";
                }
                else
                {
                    StatusTexto = $"Calibração recusada: {c.Erro}";
                }
                return;

            case "calclear":
                Estado.EscalaTexto = "—";
                StatusTexto = "Calibração apagada";
                return;

            case "tare" when c.Ok:
                StatusTexto = c.Zero is { } z
                    ? $"Zero da célula de carga registrado em {z:N0}"
                    : "Zero da célula de carga registrado";
                return;

            case "tmcping":
                StatusTexto = c.Ok
                    ? $"Driver respondeu — versão do silício 0x{c.Versao:X2}"
                    : "Driver não respondeu no endereço 0";
                return;

            case "corrente":
                if (c.Corrente is { } ma)
                {
                    Estado.CorrenteAplicada = ma;

                    // A placa limita ao teto analógico de VREF. Devolveu outro
                    // valor, o controle acompanha — senão ficaria mostrando uma
                    // corrente que não existe.
                    Config.CorrenteOperacaoDesejada = ma;
                }

                StatusTexto = $"Corrente em {Estado.CorrenteAplicada} mA";
                return;

            case "zero":
                // Zero manual: o operador afirma que o eixo está na origem, e a
                // placa aceita a afirmação. Ela também esquece o prato, porque
                // a posição dele era contada da origem anterior.
                StatusTexto = c.Ok
                    ? "Zero definido na posição atual — as posições de trabalho precisam ser regravadas"
                    : $"Zero recusado: {c.Erro}";
                return;

            case "off":
                // Parado, desligar não custa a referência: o fuso é
                // autotravante. A frase antiga dizia o contrário, e estava
                // errada desde que a placa passou a soltar o motor parado.
                StatusTexto = "Motor desligado";
                return;

            case "pos":
                StatusTexto = c.Ok
                    ? $"Posições gravadas na placa: afastada {Estado.AfastadaMm:N2} mm, "
                    + $"medição {Estado.MedicaoMm:N2} mm — que é também o limite de curso"
                    : $"Posições recusadas: {c.Erro}";
                return;

            case "posclear":
                StatusTexto = "Posições esquecidas — o limite de curso saiu junto";
                return;

            case "corrref":
                StatusTexto = c.Corrente is { } ref_ma
                    ? $"Corrente do referenciamento em {ref_ma} mA — o limiar precisa ser remedido"
                    : "Corrente do referenciamento ajustada";
                return;

            case "mover" when !c.Ok:
                // A recusa mais provável é o limite de curso, e merece
                // destaque: é o firmware impedindo que o mecanismo vá contra o
                // batente, não uma falha.
                StatusTexto = $"Movimento recusado: {c.Erro}";
                Operacao.AoRecusarMovimento("mover", c.Erro ?? "sem motivo informado");
                return;

            case "ciclar" when !c.Ok:
                StatusTexto = $"Ciclo recusado: {c.Erro}";
                Operacao.AoRecusarMovimento("ciclar", c.Erro ?? "sem motivo informado");
                return;

            case "rotina":
                // A placa avisa sozinha quando uma rotina acaba, e por quê. É
                // daqui que sai o motivo de um referenciamento que não achou
                // a origem — antes só se via que a rotina tinha parado.
                StatusTexto = c.Ok
                    ? Capitalizar(c.Resultado ?? "rotina concluída")
                    : $"A rotina parou: {c.Erro}";

                Operacao.AoTerminarRotina(c.Ok, c.Erro ?? "sem motivo informado");
                return;

            case "referenciar" when !c.Ok:
                // A operação referencia sozinha quando falta origem. Recusado,
                // ela tem de saber na hora, e não depois de 45 s esperando uma
                // busca que nunca começou.
                StatusTexto = $"Referenciamento recusado: {c.Erro}";
                Operacao.AoRecusarMovimento("referenciar", c.Erro ?? "sem motivo informado");
                return;

            case "sentido":
                StatusTexto = c.Ok
                    ? "Sentido de avanço gravado na placa"
                    : $"Sentido recusado: {c.Erro}";
                return;

            case "limites":
                StatusTexto = c.Ok
                    ? "Limites de curso gravados na placa"
                    : $"Limites recusados: {c.Erro}";
                return;
        }

        StatusTexto = c.Ok
            ? $"{c.Comando} aplicado"
            : $"{c.Comando} recusado: {c.Erro}";
    });

    private static string Capitalizar(string texto) =>
        texto.Length == 0 ? texto : char.ToUpperInvariant(texto[0]) + texto[1..];

    private void AtualizarEscala(Confirmacao c)
    {
        Estado.EscalaTexto = c.Escala is { } e && e != 0
            ? $"{e:N1} contagens/g"
            : "—";
    }

    private void AoAlterarConexao(bool estado) => NaInterface(() =>
    {
        // A porta é lida aqui, na thread da interface, e pode já ter mudado
        // desde o aviso. Para a tela isso basta: a próxima situação da busca
        // corrige o que estiver velho.
        var porta = _link.Porta;

        Estado.Conectado = estado;
        Estado.Porta     = estado && porta.Length > 0 ? porta : "—";
        StatusTexto      = estado ? $"Placa conectada em {Estado.Porta}" : "Placa desconectada";

        if (estado)
        {
            Bancada.AoConectar();
            _link.Identificar();
        }
        else
        {
            Estado.Esquecer();
            Operacao.AoPerderPlaca();
        }
    });
}
