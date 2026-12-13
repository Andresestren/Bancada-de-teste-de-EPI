using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PainelTeste.Modelo;
using PainelTeste.Protocol;

namespace PainelTeste.ViewModels;

/// <summary>As seis etapas pelas quais um ensaio passa.</summary>
/// <remarks>
/// Havia aqui uma etapa "Pronto", que mostrava uma tabela com os parâmetros e
/// pedia confirmação antes de começar. Ela saiu: os números já estão todos na
/// tela de ajustes, e repeti-los só acrescentava um clique entre o operador e
/// o ensaio.
///
/// <see cref="Preparando"/> só aparece quando há o que fazer antes de medir, e
/// hoje é uma coisa só: achar a origem, quando a placa não a tem — depois de
/// ligada, por exemplo. A tara saiu daqui. Ela acontece no começo de cada
/// medição, com o protetor no ar, e uma tara a mais na partida só acrescentava
/// cinco segundos sem melhorar número nenhum.
/// </remarks>
public enum EtapaEnsaio
{
    Identificacao = 1,
    Preparando    = 2,
    Preparo       = 3,
    Medindo       = 4,
    FimAmostra    = 5,
    FimEnsaio     = 6,
}

/// <summary>Um quadradinho de progresso.</summary>
public sealed record Marca(IBrush Fundo);

/// <summary>
/// A tela de operação: conduz o ensaio de uma etapa à seguinte.
/// </summary>
/// <remarks>
/// O layout não muda de lugar entre as etapas — só o miolo. Essa é a exigência
/// da ANSI/ISA-101 que mais pesa aqui: o operador aprende onde cada coisa fica
/// uma vez, e o que muda é o conteúdo, não a geografia da tela. Força, posição
/// e ambiente ficam na mesma faixa do começo ao fim; a ação principal fica
/// sempre no mesmo canto do rodapé.
///
/// Esta classe comanda o motor automaticamente, e por isso o ensaio só mede
/// com o eixo referenciado. Sem referência, mandar o eixo para uma posição
/// absoluta é apostar para que lado ele anda — e um motor já foi danificado
/// nessa aposta.
///
/// Um ensaio pode ser feito em dias diferentes. O que tem de acontecer de uma
/// vez é cada amostra, com as suas medições seguidas; entre uma amostra e a
/// seguinte o ensaio pode parar e ser retomado. Ver <see cref="EnsaiosAbertos"/>.
/// </remarks>
public partial class OperacaoViewModel : ObservableObject
{
    private readonly LinkSerial    _link;
    private readonly EstadoBancada _estado;
    private readonly Ajustes       _ajustes;

    public EstadoBancada Estado     => _estado;
    public Ajustes       Parametros => _ajustes;

    /// <summary>
    /// Folga sobre o tempo calculado do ciclo, antes de desistir dele.
    /// </summary>
    /// <remarks>
    /// Havia aqui um limite fixo de 40 segundos, e ele estava simplesmente
    /// errado: um curso de 15 mm a 0,5 mm/s leva 61 s só de deslocamento. O
    /// ensaio era descartado no meio, sem nada ter acontecido de errado na
    /// bancada.
    ///
    /// Tempo de espera não é número a arbitrar: sai da distância e da
    /// velocidade, que o programa conhece. O dobro mais dez segundos cobre as
    /// rampas, as pausas nos extremos e a latência da telemetria, sem dar tanta
    /// folga que um ciclo travado de verdade demore a ser percebido.
    /// </remarks>
    private const double FOLGA_REPOSICIONAMENTO = 2.0;
    private const double MARGEM_REPOSICIONAMENTO_S = 10;

    /// <summary>
    /// Quanto uma perna do deslocamento pode demorar, pelos números do ensaio.
    /// </summary>
    /// <remarks>
    /// Uma perna, e não a ida e volta: o reposicionamento deixou de ser um
    /// movimento só. Entre afastar e devolver cabe agora a tara, que precisa
    /// acontecer com o protetor no ar, e cada trecho é cronometrado por conta
    /// própria. Trecho travado é identificado onde travou.
    /// </remarks>
    private double LimiteMovimentoS
    {
        get
        {
            var passos = Math.Abs(_estado.PosMedicao - _estado.PosAfastada);
            var sps    = Math.Max(1, _ajustes.VelocidadeEnsaioSps);

            return (passos / (double)sps) * FOLGA_REPOSICIONAMENTO
                 + MARGEM_REPOSICIONAMENTO_S;
        }
    }

    private readonly DispatcherTimer _relogio = new()
    {
        Interval = TimeSpan.FromMilliseconds(200)
    };

    /// <summary>
    /// Cronômetro da medição.
    /// </summary>
    /// <remarks>
    /// O tempo decorrido sai daqui, e não da contagem de disparos do
    /// temporizador. Um DispatcherTimer atrasa a cada quadro perdido e o erro
    /// acumula; em 120 s daria para sair da janela de ± 5 s que a norma
    /// permite, sem nada na tela indicando isso.
    /// </remarks>
    private readonly Stopwatch _cronometro = new();

    private Ensaio?  _ensaio;
    private Amostra? _amostra;

    /// <summary>Quantas amostras do ensaio aberto estão gravadas em disco.</summary>
    /// <remarks>
    /// Separado da contagem de amostras fechadas porque as duas podem
    /// divergir: a gravação ao fechar uma amostra pode falhar. Dizer ao
    /// operador que as amostras estão guardadas quando não estão seria pior do
    /// que não dizer nada.
    /// </remarks>
    private int _amostrasGuardadas;

    /// <summary>
    /// Dentro de Medindo, o que está acontecendo.
    /// </summary>
    /// <remarks>
    /// Eram duas fases e viraram cinco, porque a tara entrou no meio do
    /// reposicionamento. O lugar dela não é negociável: a tara precisa do prato
    /// VAZIO, e no começo de uma medição o protetor ainda está apoiado, deixado
    /// ali pela medição anterior. Tarar nesse instante zeraria exatamente a
    /// força que se quer medir, e o ensaio inteiro sairia marcando perto de
    /// zero sem nenhum sinal de erro.
    ///
    /// Por isso: afasta, deixa assentar, tara com o protetor no ar, devolve, e
    /// só então começa a contagem. A liberação continua sendo a chegada à
    /// posição de medição, que é de onde a norma conta os 120 s.
    /// </remarks>
    private enum Fase { Afastando, Assentando, TarandoNoAr, Devolvendo, Acomodando }

    private Fase _fase;
    private bool _viuMovimentoComecar;
    private bool _viuTaraComecar;
    private int  _ultimoSegundoTracado = -1;

    /// <summary>Cronômetro das fases do reposicionamento.</summary>
    /// <remarks>
    /// Separado do cronômetro da leitura de propósito. O da leitura mede os
    /// 120 s que a norma exige e não pode ser reiniciado por conta de uma troca
    /// de fase; este aqui existe só para cobrar prazo de cada trecho.
    /// </remarks>
    private readonly Stopwatch _cronoFase = new();

    /// <summary>Prazo da tara de cada medição.</summary>
    /// <remarks>
    /// São 5 descartes e 50 conversões a 10 SPS, ou seja 5,5 s de trabalho.
    /// Quinze cobrem conversões perdidas sem deixar a tela parada para sempre.
    /// </remarks>
    private const double LIMITE_TARA_S = 15;

    /// <summary>Conversões promediadas na tara. A 10 SPS, 50 são 5 s.</summary>
    private const int AMOSTRAS_TARA = 50;

    // ----- Preparativos automáticos ----------------------------------------

    /// <summary>Dentro de Preparando, qual passo está correndo.</summary>
    private enum Preparativo { Nenhum, Referenciando }

    private Preparativo _preparativo = Preparativo.Nenhum;
    private readonly Stopwatch _cronoPreparo = new();

    /// <summary>Prazo do autorreferenciamento antes de desistir.</summary>
    /// <remarks>
    /// A busca na placa desiste sozinha em 30 s. Os 45 aqui dão folga para a
    /// desaceleração, o recuo e o pacote de telemetria que conta a novidade,
    /// sem que os dois prazos briguem para ver quem avisa primeiro.
    /// </remarks>
    private const double LIMITE_REFERENCIA_S = 45;

    // ----- O procedimento deste ensaio ----------------------------------
    //
    // Lido do ensaio quando há um, e dos ajustes só antes de ele existir.
    //
    // Antes era sempre dos ajustes, ao vivo, e isso já estava errado antes de
    // existir retomada: trocar 12 por 3 nos ajustes no meio de uma amostra
    // encurtava a amostra em andamento. Com o ensaio retomado em outro dia
    // ficaria pior — as amostras de amanhã seguiriam um procedimento diferente
    // das de ontem, e o ensaio misturaria os dois.

    private int MedicoesPorAmostra => _ensaio?.MedicoesPorAmostra ?? _ajustes.MedicoesPorAmostra;
    private int TempoLeituraS      => _ensaio?.TempoLeituraS      ?? _ajustes.TempoLeituraS;
    private int TotalAmostras      => _ensaio?.TotalAmostras      ?? _ajustes.TotalAmostras;

    private readonly MemoriaCampos _memoria = MemoriaCampos.Carregar();

    public OperacaoViewModel(LinkSerial link, EstadoBancada estado, Ajustes ajustes)
    {
        _link    = link;
        _estado  = estado;
        _ajustes = ajustes;

        // O operador quase sempre é o mesmo: já vem preenchido com quem
        // iniciou o último ensaio.
        Operador = OperadorSugerido;

        AtualizarAbertos();

        // Mexer no número de medições ou de amostras muda o que a lateral
        // mostra e quantos quadradinhos de progresso existem. Sem isto, trocar
        // 12 por 3 nos ajustes deixaria a tela de operação exibindo 12.
        _ajustes.PropertyChanged += (_, _) => NotificarProcedimento();

        _relogio.Tick += (_, _) => Pulsar();
        _relogio.Start();
    }

    // ----- Identificação do ensaio -----------------------------------------
    //
    // Entrada do operador, e nada da telemetria escreve aqui.

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Contexto))]
    [NotifyPropertyChangedFor(nameof(PodeAvancar))]
    [NotifyPropertyChangedFor(nameof(AvisoOsAberta))]
    private string _os = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PodeAvancar))]
    private string _operador = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Contexto))]
    [NotifyPropertyChangedFor(nameof(PodeAvancar))]
    private string _modelo = "";

    public List<string> Tipos { get; } = new()
    {
        "Concha",
        "Concha acoplada a capacete",
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Contexto))]
    private string _tipo = "Concha";

    /// <summary>O que está na bancada, resumido para o cabeçalho.</summary>
    public string Contexto
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Os) && string.IsNullOrWhiteSpace(Modelo))
                return "nenhum ensaio aberto";

            var os = string.IsNullOrWhiteSpace(Os) ? "sem OS" : $"OS {Os}";
            var mo = string.IsNullOrWhiteSpace(Modelo) ? "sem modelo" : Modelo;

            return $"{os} · {mo} · {Tipo.ToLowerInvariant()}";
        }
    }

    // ----- Memória da identificação ----------------------------------------
    //
    // O que já foi digitado volta como sugestão enquanto se digita. Uma cópia
    // nova a cada leitura, e não a lista da memória: a caixa de sugestões só
    // percebe que a lista mudou quando recebe outra lista, não quando a mesma
    // ganha um item.

    // O "operador padrão" dos ajustes saiu: não tinha campo na tela, e a
    // memória dos campos já devolve quem iniciou o último ensaio.
    private string OperadorSugerido => _memoria.UltimoOperador ?? "";

    public string[] SugestoesOperador => _memoria.Operadores.ToArray();
    public string[] SugestoesOs       => _memoria.Ordens.ToArray();
    public string[] SugestoesModelo   => _memoria.Modelos.ToArray();

    private void NotificarSugestoes()
    {
        OnPropertyChanged(nameof(SugestoesOperador));
        OnPropertyChanged(nameof(SugestoesOs));
        OnPropertyChanged(nameof(SugestoesModelo));
    }

    // ----- Ensaios em andamento --------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HaAbertos))]
    [NotifyPropertyChangedFor(nameof(AvisoOsAberta))]
    private IReadOnlyList<EnsaioAbertoItem> _abertos = Array.Empty<EnsaioAbertoItem>();

    public bool HaAbertos => Abertos.Count > 0;

    /// <summary>
    /// A OS digitada já tem um ensaio em andamento.
    /// </summary>
    /// <remarks>
    /// O engano que isto evita é começar de novo, pela amostra 1, um ensaio
    /// que só precisava ser continuado. Não impede — refazer um ensaio do zero
    /// pode ser exatamente o que se quer —, só avisa.
    /// </remarks>
    public string AvisoOsAberta =>
        !string.IsNullOrWhiteSpace(Os)
     && Abertos.Any(a => string.Equals(a.Resumo.Os.Trim(), Os.Trim(),
                                       StringComparison.OrdinalIgnoreCase))
            ? "Esta OS já tem um ensaio em andamento. Para retomá-lo, use Continuar na lista."
            : "";

    private void AtualizarAbertos()
    {
        Abertos = EnsaiosAbertos.Listar()
                                .Select(r => new EnsaioAbertoItem(r, ContinuarEnsaio, DescartarEnsaio))
                                .ToArray();

        LiberarAbertos();
    }

    private void LiberarAbertos()
    {
        var pode = NaIdentificacao && BancadaEmCondicao;

        foreach (var a in Abertos) a.PodeContinuar = pode;
    }

    // ----- Avisos ----------------------------------------------------------

    /// <summary>A notícia mais recente do ensaio, no rodapé da tela.</summary>
    /// <remarks>
    /// Antes os avisos iam para a linha de estado da janela, misturados com a
    /// narração de cada comando — "tare aplicado", "Motor desligado". O
    /// operador não precisa de nada daquilo, e a linha saiu desta tela. Aqui
    /// fica só o que muda o que ele faz a seguir: onde o ensaio foi gravado,
    /// que uma amostra foi descartada, que o andamento não pôde ser guardado.
    /// </remarks>
    [ObservableProperty] private string _mensagem = "";

    /// <summary>Por que o ensaio parou, em destaque na identificação.</summary>
    /// <remarks>
    /// Separado da mensagem porque pede atenção de outro jeito: uma amostra
    /// interrompida pode ter caído com o operador longe da bancada, e é a
    /// primeira coisa que ele precisa ver quando voltar.
    /// </remarks>
    [ObservableProperty] private string _interrupcao = "";

    // ----- Etapa -----------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NaIdentificacao))]
    [NotifyPropertyChangedFor(nameof(Preparando))]
    [NotifyPropertyChangedFor(nameof(NoPreparo))]
    [NotifyPropertyChangedFor(nameof(Medindo))]
    [NotifyPropertyChangedFor(nameof(NoFimDaAmostra))]
    [NotifyPropertyChangedFor(nameof(NoFimDoEnsaio))]
    [NotifyPropertyChangedFor(nameof(AcaoPrincipal))]
    [NotifyPropertyChangedFor(nameof(AcaoSecundaria))]
    [NotifyPropertyChangedFor(nameof(TemAcaoSecundaria))]
    [NotifyPropertyChangedFor(nameof(PodeAvancar))]
    [NotifyPropertyChangedFor(nameof(PodeTestar))]
    [NotifyPropertyChangedFor(nameof(TextoFase))]
    [NotifyPropertyChangedFor(nameof(Reposicionando))]
    [NotifyPropertyChangedFor(nameof(TarandoNaMedicao))]
    private EtapaEnsaio _etapa = EtapaEnsaio.Identificacao;

    public bool NaIdentificacao => Etapa == EtapaEnsaio.Identificacao;
    public bool Preparando      => Etapa == EtapaEnsaio.Preparando;
    public bool NoPreparo       => Etapa == EtapaEnsaio.Preparo;
    public bool Medindo         => Etapa == EtapaEnsaio.Medindo;
    public bool NoFimDaAmostra  => Etapa == EtapaEnsaio.FimAmostra;
    public bool NoFimDoEnsaio   => Etapa == EtapaEnsaio.FimEnsaio;

    // ----- Progresso -------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MarcasAmostra))]
    [NotifyPropertyChangedFor(nameof(TextoAmostra))]
    [NotifyPropertyChangedFor(nameof(AcaoPrincipal))]
    [NotifyPropertyChangedFor(nameof(AcaoSecundaria))]
    [NotifyPropertyChangedFor(nameof(TemAcaoSecundaria))]
    [NotifyPropertyChangedFor(nameof(UltimaAmostra))]
    private int _numeroAmostra = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MarcasMedicao))]
    [NotifyPropertyChangedFor(nameof(TextoMedicao))]
    private int _numeroMedicao;

    public string TextoAmostra  => $"de {TotalAmostras}";
    public string TextoMedicao  => $"de {MedicoesPorAmostra}";
    public bool   UltimaAmostra => NumeroAmostra >= TotalAmostras;

    private static readonly IBrush MarcaFechada = new SolidColorBrush(Color.FromRgb(0x4A, 0x4A, 0x4A));
    private static readonly IBrush MarcaAtual   = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x14));
    private static readonly IBrush MarcaFutura  = new SolidColorBrush(Color.FromRgb(0x7A, 0x7A, 0x7A));

    public IReadOnlyList<Marca> MarcasAmostra =>
        Enumerable.Range(1, Math.Max(1, TotalAmostras))
                  .Select(n => new Marca(
                      n <  NumeroAmostra ? MarcaFechada :
                      n == NumeroAmostra ? MarcaAtual   : MarcaFutura))
                  .ToArray();

    public IReadOnlyList<Marca> MarcasMedicao =>
        Enumerable.Range(1, Math.Max(1, MedicoesPorAmostra))
                  .Select(n => new Marca(
                      n <  NumeroMedicao ? MarcaFechada :
                      n == NumeroMedicao ? MarcaAtual   : MarcaFutura))
                  .ToArray();

    /// <summary>A amostra em andamento, para a parcial da lateral.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TemParcial))]
    [NotifyPropertyChangedFor(nameof(MargemLinhaMedia))]
    private Amostra? _amostraAtual;

    /// <summary>Há amostra aberta, com ao menos uma medição.</summary>
    public bool TemParcial => AmostraAtual is { Registradas: > 0 };

    /// <summary>
    /// Onde a linha da média cruza o gráfico das medições.
    /// </summary>
    /// <remarks>
    /// Sai como margem, e não como coordenada de Canvas, para a linha poder
    /// esticar na largura toda do painel sem ninguém fixar essa largura em
    /// pixels aqui.
    /// </remarks>
    public Thickness MargemLinhaMedia => new(0, AmostraAtual?.LinhaMediaPx ?? 0, 0, 0);

    /// <summary>As amostras já fechadas.</summary>
    public IReadOnlyList<Amostra> Fechadas =>
        _ensaio?.Amostras.Where(a => a.Registradas >= MedicoesPorAmostra).ToArray()
        ?? Array.Empty<Amostra>();

    [ObservableProperty] private Ensaio? _ensaioFechado;

    /// <summary>O ensaio fechado já foi gravado na pasta de saída.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AcaoPrincipal))]
    [NotifyPropertyChangedFor(nameof(AcaoSecundaria))]
    [NotifyPropertyChangedFor(nameof(TemAcaoSecundaria))]
    private bool _ensaioSalvo;

    // ----- Medição em curso ------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoRestante))]
    [NotifyPropertyChangedFor(nameof(LarguraDecorrido))]
    private double _segundosDecorridos;

    public string TextoRestante =>
        Math.Max(0, Math.Ceiling(TempoLeituraS - SegundosDecorridos))
            .ToString("N0");

    /// <summary>Largura da barra de tempo, em pixels.</summary>
    public double LarguraDecorrido => TempoLeituraS > 0
        ? Math.Clamp(SegundosDecorridos / TempoLeituraS, 0, 1) * Medidor.LARGURA
        : 0;

    /// <summary>
    /// O que a bancada está fazendo enquanto recoloca o protetor.
    /// </summary>
    /// <remarks>
    /// Na acomodação não há frase: a contagem e a força bastam, e a tela só
    /// mostra esta linha enquanto <see cref="Reposicionando"/>. A leitura que
    /// vale continua sendo uma só, no instante em que a contagem chega a zero,
    /// como pede a EN 13819-1 (4.4.3.2.4) — não a média dos 120 s.
    /// </remarks>
    public string TextoFase => _fase switch
    {
        Fase.Afastando   => "Afastando o protetor do prato",
        Fase.Assentando  => "Deixando a bancada assentar",
        Fase.TarandoNoAr => "Tarando a célula com o prato vazio",
        Fase.Devolvendo  => "Devolvendo o protetor ao prato",
        _                => "",
    };

    /// <summary>Ainda não é hora de ler: o protetor está sendo recolocado.</summary>
    public bool Reposicionando => Medindo && _fase != Fase.Acomodando;

    /// <summary>Barra de andamento da tara, durante a medição.</summary>
    public bool TarandoNaMedicao => Medindo && _fase == Fase.TarandoNoAr;

    /// <summary>Largura da barra de andamento da tara, em pixels.</summary>
    public double LarguraProgresso => _estado.TaraProgresso * 3.0;

    /// <summary>
    /// A curva de acomodação, uma barra por segundo.
    /// </summary>
    /// <remarks>
    /// A norma pede o valor num instante, mas quem opera precisa ver a
    /// tendência: força que ainda sobe no segundo 110 indica protetor mal
    /// assentado, e isso não aparece num número só.
    ///
    /// A escala começa em zero de propósito, ao contrário do gráfico das doze
    /// medições: aqui o que interessa é a subida e o patamar, não a dispersão.
    /// </remarks>
    [ObservableProperty] private IReadOnlyList<Barra> _traco = Array.Empty<Barra>();

    private readonly List<double> _amostradas = new();

    // ----- Preparo ---------------------------------------------------------

    /// <summary>Folga para dar o eixo como chegado ao prato, em passos.</summary>
    /// <remarks>
    /// A contagem de passos é exata, e um deslocamento termina no passo pedido.
    /// A folga existe só para não depender disso: dois passos são um
    /// micrômetro e pouco.
    /// </remarks>
    private const int TOLERANCIA_PRATO = 2;

    /// <summary>O eixo está na posição de medição.</summary>
    private bool NoPrato => Math.Abs(_estado.Posicao - _estado.PosMedicao) <= TOLERANCIA_PRATO;

    public string TextoInstrucaoPreparo =>
        _estado.RotinaAtiva             ? "Observe se o protetor se mantém no lugar"
      : _estado.Movendo || !NoPrato     ? "Aguarde o eixo chegar ao prato"
      :                                   "Posicione o protetor com as conchas centralizadas no prato de medição";

    /// <summary>Quantas vezes tentar levar o eixo ao prato antes de desistir.</summary>
    private const int TENTATIVAS_PRATO = 3;

    /// <summary>Há um envio ao prato esperando o eixo parar.</summary>
    /// <remarks>
    /// O envio não sai na hora quando o eixo ainda está andando — depois de
    /// uma amostra cancelada no meio do deslocamento, por exemplo. A placa
    /// recusa movimento novo com o eixo em movimento. Antes, com a tara de
    /// cinco segundos no caminho, esse caso não tinha como aparecer: quando o
    /// comando saía, o eixo já tinha parado havia muito. Sem a tara, o comando
    /// chegaria com o eixo ainda freando, seria recusado, e o operador
    /// encaixaria o protetor fora do prato.
    /// </remarks>
    private bool _pratoPendente;
    private int  _tentativasPrato;

    // ----- Preparativos ----------------------------------------------------

    public string TextoPreparativo => _preparativo switch
    {
        Preparativo.Referenciando => "PROCURANDO O FIM DE CURSO",
        _                         => "PREPARANDO A BANCADA",
    };

    public string DetalhePreparativo => _preparativo switch
    {
        Preparativo.Referenciando =>
            "O motor avança até a castanha encostar no corpo dele. É o ponto de origem.",

        _ => "",
    };

    // ----- Ações do rodapé -------------------------------------------------

    public string AcaoPrincipal => Etapa switch
    {
        EtapaEnsaio.Identificacao => "Iniciar",
        EtapaEnsaio.Preparando    => "Preparando a bancada",
        EtapaEnsaio.Preparo       => "Posicionado, medir",
        EtapaEnsaio.Medindo       => "Aguardando a medição",
        EtapaEnsaio.FimAmostra    => UltimaAmostra ? "Fechar ensaio" : "Trocar protetor e seguir",
        EtapaEnsaio.FimEnsaio     => EnsaioSalvo ? "Novo ensaio" : "Salvar o ensaio",
        _                   => "",
    };

    /// <remarks>
    /// Vazia quando não há segunda ação que faça sentido, e o botão some. Na
    /// última amostra, "continuar outro dia" não tem o que continuar; depois
    /// de salvo, "novo ensaio" já é a ação principal.
    /// </remarks>
    public string AcaoSecundaria => Etapa switch
    {
        EtapaEnsaio.Identificacao => "Limpar campos",
        EtapaEnsaio.Preparando    => "Cancelar",
        EtapaEnsaio.Preparo       => "Voltar",
        EtapaEnsaio.Medindo       => "Cancelar a amostra",
        EtapaEnsaio.FimAmostra    => UltimaAmostra ? "" : "Continuar outro dia",
        EtapaEnsaio.FimEnsaio     => EnsaioSalvo ? "" : "Novo ensaio",
        _                   => "",
    };

    public bool TemAcaoSecundaria => AcaoSecundaria.Length > 0;

    /// <summary>
    /// A ação principal está disponível.
    /// </summary>
    /// <remarks>
    /// Na identificação o portão é duplo: os campos preenchidos, e a bancada em
    /// condição de medir. É mais honesto desabilitar o botão e deixar o aviso
    /// explicando do que aceitar o clique e falhar depois.
    ///
    /// No preparo, o eixo tem de estar parado no prato. Medir com ele em outro
    /// lugar seria montar o protetor numa separação e medir em outra.
    /// </remarks>
    public bool PodeAvancar => Etapa switch
    {
        EtapaEnsaio.Identificacao => CamposPreenchidos && BancadaEmCondicao,

        EtapaEnsaio.Preparando    => false,
        EtapaEnsaio.Preparo       => _estado.Conectado && !_estado.Movendo
                                  && !_estado.RotinaAtiva && NoPrato,
        EtapaEnsaio.Medindo       => false,
        EtapaEnsaio.FimAmostra    => true,
        EtapaEnsaio.FimEnsaio     => true,
        _                   => false,
    };

    /// <summary>O teste de movimento pode rodar agora.</summary>
    public bool PodeTestar =>
        NoPreparo && _estado.Conectado && _estado.PosicoesOk
     && !_estado.Movendo && !_estado.RotinaAtiva;

    public bool CamposPreenchidos =>
        _ajustes.SemTravas
     || (!string.IsNullOrWhiteSpace(Os)
      && !string.IsNullOrWhiteSpace(Modelo)
      && !string.IsNullOrWhiteSpace(Operador));

    /// <summary>
    /// A bancada pode começar ou continuar um ensaio.
    /// </summary>
    /// <remarks>
    /// O modo sem travas derruba as exigências de QUALIDADE — calibração e
    /// ambiente dentro da faixa — porque quem está depurando precisa
    /// justamente das condições que elas barram.
    ///
    /// O que ele não derruba é a exigência de SEGURANÇA: posições de trabalho
    /// gravadas e a escala do eixo certa. Sem elas, mandar o eixo para uma
    /// posição absoluta é apostar onde ele para, e essa aposta já custou um
    /// motor nesta bancada. Desligar uma trava para poder testar é uma coisa;
    /// desligar a que impede o equipamento de se destruir é outra.
    ///
    /// A referência não entra aqui: falta dela não impede começar, porque o
    /// ensaio referencia sozinho antes de mover qualquer coisa.
    /// </remarks>
    public bool BancadaEmCondicao =>
        _estado.Conectado
     && _estado.PosicoesOk
     && !_estado.EscalaSuspeita
     && (_ajustes.SemTravas
         || (_estado.Calibrada
          && !_estado.MedidorTemperatura.ForaDaFaixa
          && !_estado.MedidorUmidade.ForaDaFaixa));

    /// <summary>O que falta na bancada para Iniciar e Continuar liberarem.</summary>
    /// <remarks>
    /// Só a bancada, e não os campos: os campos vazios estão à vista logo
    /// acima, e Continuar nem usa os campos — o ensaio retomado traz os dele.
    /// </remarks>
    public string TextoImpedimento =>
        !_estado.Conectado                       ? "Conecte a bancada"
      : !_estado.PosicoesOk                      ? "Grave as duas posições de trabalho em Ajustes"
      : _estado.EscalaSuspeita                   ? "O driver está na divisão de passo errada"
      : _ajustes.SemTravas                       ? ""
      : !_estado.Calibrada                       ? "Calibre a célula de carga em Ajustes"
      : _estado.MedidorTemperatura.ForaDaFaixa   ? "Temperatura fora da faixa"
      : _estado.MedidorUmidade.ForaDaFaixa       ? "Umidade fora da faixa"
      :                                            "";

    [RelayCommand]
    private void Avancar()
    {
        if (!PodeAvancar) return;

        switch (Etapa)
        {
            case EtapaEnsaio.Identificacao:
                Interrupcao = "";
                Mensagem    = "";

                _ensaio            = new Ensaio(Os.Trim(), Operador.Trim(), Modelo.Trim(), Tipo, _ajustes);
                _amostrasGuardadas = 0;
                EnsaioSalvo        = false;

                // Lembrados na partida, e não no fim: um ensaio continuado
                // amanhã já precisa estar nas sugestões hoje.
                _memoria.Lembrar(Operador, Os, Modelo);
                NotificarSugestoes();

                NumeroAmostra = 1;
                NumeroMedicao = 0;
                NotificarProcedimento();

                IniciarPreparativos();
                break;

            case EtapaEnsaio.Preparo:
                IniciarMedicao();
                break;

            case EtapaEnsaio.FimAmostra:
                if (UltimaAmostra)
                {
                    EnsaioFechado = _ensaio;
                    Etapa         = EtapaEnsaio.FimEnsaio;
                }
                else
                {
                    NumeroAmostra++;
                    NumeroMedicao = 0;
                    AmostraAtual  = null;

                    // Cada amostra recomeça pelos preparativos, que só fazem
                    // alguma coisa se a origem tiver caído. O zero da célula
                    // não precisa ser tirado aqui: cada medição tira o seu.
                    IniciarPreparativos();
                }
                break;

            case EtapaEnsaio.FimEnsaio:
                if (EnsaioSalvo) Reiniciar();
                else             Salvar();
                break;
        }
    }

    [RelayCommand]
    private void Recuar()
    {
        switch (Etapa)
        {
            case EtapaEnsaio.Identificacao:
                Os          = "";
                Modelo      = "";
                Operador    = OperadorSugerido;
                Interrupcao = "";
                Mensagem    = "";
                break;

            case EtapaEnsaio.Preparando:
                _link.CancelarRotina();
                SairDoEnsaio();
                break;

            case EtapaEnsaio.Preparo:
                // Interrompe o teste de movimento, se estiver rodando.
                _link.CancelarRotina();
                SairDoEnsaio();
                break;

            case EtapaEnsaio.Medindo:
                CancelarAmostra();
                break;

            case EtapaEnsaio.FimAmostra:
                if (!UltimaAmostra) ContinuarOutroDia();
                break;

            case EtapaEnsaio.FimEnsaio:
                if (EnsaioSalvo) return;

                Reiniciar();
                Mensagem = "O ensaio não foi salvo e continua na lista, para salvar depois";
                break;
        }
    }

    // ----- Preparativos automáticos ----------------------------------------

    /// <summary>
    /// Põe a bancada em condição de medir, sem pedir nada ao operador.
    /// </summary>
    /// <remarks>
    /// Com a origem de pé, não há nada a preparar e o ensaio vai direto para
    /// o preparo do protetor — a tela de preparativos nem aparece. Sem origem,
    /// a bancada procura o fim de curso sozinha: o operador não tem de ir aos
    /// ajustes, nem saber que precisava.
    /// </remarks>
    private void IniciarPreparativos()
    {
        if (_estado.EixoConfiavel)
        {
            TerminarPreparativos();
            return;
        }

        Etapa        = EtapaEnsaio.Preparando;
        _preparativo = Preparativo.Referenciando;
        _cronoPreparo.Restart();

        // O mesmo pedido do botão da tela de ajustes, pelo mesmo caminho. Até
        // aqui esta chamada mandava sentido +1 fixo, o lado do prato, enquanto
        // o botão de ajustes procurava no recuo — o lado do batente do motor,
        // onde a origem precisa ficar.
        _ajustes.Referenciar(_link);

        NotificarPreparativo();
    }

    /// <summary>Terminados os preparativos, chama o operador.</summary>
    private void TerminarPreparativos()
    {
        _preparativo = Preparativo.Nenhum;
        _cronoPreparo.Stop();

        NotificarPreparativo();

        if (_ensaio == null) return;

        _amostra     = _ensaio.Abrir(NumeroAmostra);
        AmostraAtual = _amostra;

        NumeroMedicao = 0;
        Etapa         = EtapaEnsaio.Preparo;

        /*
         * O eixo vai para a posição de medição ANTES de o protetor ser
         * colocado. É onde ele repousa sobre o prato, e é a geometria em que
         * precisa ser encaixado — posicioná-lo com o eixo parado em outro lugar
         * seria montar numa separação e medir em outra.
         */
        LevarAoPrato();
    }

    /// <summary>Desiste dos preparativos e diz por quê.</summary>
    private void AbandonarPreparativos(string motivo)
    {
        _link.CancelarRotina();

        SairDoEnsaio();

        Interrupcao = motivo;
    }

    /// <summary>Um pulso do relógio enquanto os preparativos correm.</summary>
    private void PulsarPreparativos()
    {
        if (_preparativo != Preparativo.Referenciando) return;

        // Pronto quando a origem vale E a rotina terminou. Com a rotina ainda
        // de pé, o movimento seguinte seria recusado pela placa.
        if (_estado.EixoConfiavel && !_estado.RotinaAtiva)
        {
            TerminarPreparativos();
            return;
        }

        if (!_estado.RotinaAtiva && _cronoPreparo.Elapsed.TotalSeconds > LIMITE_REFERENCIA_S)
            AbandonarPreparativos(
                $"O referenciamento passou de {LIMITE_REFERENCIA_S:N0} s sem achar o fim de curso.");
    }

    private void NotificarPreparativo()
    {
        OnPropertyChanged(nameof(TextoPreparativo));
        OnPropertyChanged(nameof(DetalhePreparativo));
    }

    /// <summary>Manda o eixo para o prato, agora ou assim que ele parar.</summary>
    private void LevarAoPrato()
    {
        _pratoPendente   = true;
        _tentativasPrato = 0;

        EnviarAoPrato();
    }

    private void EnviarAoPrato()
    {
        if (!_pratoPendente || !NoPreparo) return;

        if (!_estado.Conectado || _estado.Movendo || _estado.RotinaAtiva) return;

        _pratoPendente = false;

        if (NoPrato) return;

        _tentativasPrato++;

        _link.MoverPara(_estado.PosMedicao, _ajustes.VelocidadeEnsaioSps);
    }

    // ----- Condução da amostra ---------------------------------------------

    /// <summary>
    /// Começa uma medição: afasta, tara no ar, devolve, e o tempo corre.
    /// </summary>
    /// <remarks>
    /// Toda medição começa por um deslocamento, inclusive a primeira. O que a
    /// norma cronometra é o tempo desde a liberação, e é o deslocamento que
    /// libera — medir a partir de onde o operador deixou a concha mediria outra
    /// coisa.
    ///
    /// A sequência passou a ser conduzida daqui, e não pela rotina de ciclo da
    /// placa, porque a tara precisa acontecer no meio dela. É uma troca
    /// consciente: a rotina na placa sobrevivia a um engasgo do enlace USB, e
    /// esta não. Em compensação, uma queda de enlace já derrubava a amostra de
    /// qualquer jeito, e o que se ganha é um zero por medição em vez de um por
    /// amostra. Os prazos de cada trecho ficam logo abaixo, e um trecho que não
    /// termina é apontado pelo nome.
    /// </remarks>
    private void IniciarMedicao()
    {
        NumeroMedicao++;

        Mensagem = "";

        _amostradas.Clear();
        Traco                 = Array.Empty<Barra>();
        _ultimoSegundoTracado = -1;
        SegundosDecorridos    = 0;
        _quadrosRuins         = 0;

        Etapa = EtapaEnsaio.Medindo;

        // Afastar primeiro. A ordem importa e já esteve invertida: o ciclo
        // terminava com o protetor levantado e os 120 s corriam com o prato
        // descarregado. A norma conta da LIBERAÇÃO, e a medição acontece com o
        // protetor repousando — então o último movimento devolve ao prato.
        IrParaFase(Fase.Afastando);

        _link.MoverPara(_estado.PosAfastada, _ajustes.VelocidadeEnsaioSps);
    }

    /// <summary>Troca a fase da medição e zera o cronômetro do trecho.</summary>
    private void IrParaFase(Fase fase)
    {
        _fase                = fase;
        _viuMovimentoComecar = false;

        _cronoFase.Restart();

        OnPropertyChanged(nameof(TextoFase));
        OnPropertyChanged(nameof(Reposicionando));
        OnPropertyChanged(nameof(TarandoNaMedicao));
    }

    /// <summary>
    /// Conduz o reposicionamento, trecho a trecho.
    /// </summary>
    /// <remarks>
    /// Cada trecho espera o eixo COMEÇAR a andar antes de esperá-lo parar.
    /// Entre mandar o comando e a placa reportar movimento há dois ou três
    /// pacotes de atraso, e sem essa espera o "parado" do primeiro instante
    /// passaria por "já chegou" — a sequência inteira atravessaria em um pulso
    /// do relógio, com o eixo ainda no lugar.
    /// </remarks>
    private void ConduzirReposicionamento()
    {
        var decorrido = _cronoFase.Elapsed.TotalSeconds;

        switch (_fase)
        {
            case Fase.Afastando:
                if (!MovimentoTerminou(decorrido, "afastar o protetor")) return;

                // Assentar antes de tarar: a estrutura ainda vibra do
                // deslocamento, e promediar vibração é promediar ruído.
                IrParaFase(Fase.Assentando);
                return;

            case Fase.Assentando:
                if (decorrido * 1000 < _ajustes.PausaCicloMs) return;

                IrParaFase(Fase.TarandoNoAr);
                _viuTaraComecar = false;

                // A placa desliga o motor sozinha antes de promediar.
                _link.Tarar(AMOSTRAS_TARA);
                return;

            case Fase.TarandoNoAr:
                // Esperar a tara COMEÇAR antes de esperá-la terminar. Entre
                // mandar e a placa reportar há dois ou três pacotes de atraso,
                // e sem isso o "não está tarando" do primeiro instante passaria
                // por "já terminou".
                if (!_viuTaraComecar)
                {
                    if (_estado.Tarando) _viuTaraComecar = true;
                    else if (decorrido > LIMITE_TARA_S)
                        AbortarPorFalha("a placa não começou a tara da medição");

                    return;
                }

                if (_estado.Tarando)
                {
                    if (decorrido > LIMITE_TARA_S)
                        AbortarPorFalha($"a tara passou de {LIMITE_TARA_S:N0} s sem terminar");

                    return;
                }

                IrParaFase(Fase.Devolvendo);
                _link.MoverPara(_estado.PosMedicao, _ajustes.VelocidadeEnsaioSps);
                return;

            case Fase.Devolvendo:
                // A chegada aqui É a liberação, e é dela que a norma conta.
                if (!MovimentoTerminou(decorrido, "devolver o protetor ao prato")) return;

                ComecarAcomodacao();
                return;
        }
    }

    /// <summary>O eixo começou a andar e já parou.</summary>
    private bool MovimentoTerminou(double decorrido, string oQueFazia)
    {
        if (!_viuMovimentoComecar)
        {
            if (_estado.Movendo) { _viuMovimentoComecar = true; return false; }

            if (decorrido > LIMITE_PARTIDA_S)
                AbortarPorFalha($"a placa não começou a {oQueFazia}");

            return false;
        }

        if (_estado.Movendo)
        {
            if (decorrido > LimiteMovimentoS)
                AbortarPorFalha($"passou de {LimiteMovimentoS:N0} s para {oQueFazia}");

            return false;
        }

        return true;
    }

    /// <summary>Prazo para o eixo sair do lugar depois do comando.</summary>
    private const double LIMITE_PARTIDA_S = 5;

    /// <summary>Quadros seguidos acusando falha antes de derrubar a amostra.</summary>
    /// <remarks>
    /// Três quadros são 600 ms a 5 Hz. Abaixo disso, um artefato de leitura
    /// derruba um ensaio de duas horas; acima, uma falha real demora demais a
    /// parar o eixo. A contagem zera em qualquer quadro bom, então só uma
    /// sequência ininterrupta aborta.
    /// </remarks>
    private const int QUADROS_ATE_ABORTAR = 3;

    private int _quadrosRuins;

    private void ComecarAcomodacao()
    {
        IrParaFase(Fase.Acomodando);

        /*
         * O motor sai de cena no instante em que a medição começa.
         *
         * Energizado, ele contamina a leitura da célula. O reposicionamento
         * acabou de terminar e os próximos 120 s são de leitura pura — não há
         * nada para o motor fazer, e tudo para ele atrapalhar.
         *
         * A placa já solta o motor sozinha logo depois de qualquer movimento.
         * O pedido aqui é para não depender disso no instante que mais
         * importa: a contagem começa agora, e o motor sai agora.
         *
         * Desligar com o eixo parado não custa a referência: o fuso é
         * autotravante e, na posição de medição, o protetor apoia no prato e
         * não no anteparo de deslocamento, então não há força axial que o
         * faça girar. O
         * próximo movimento reenergiza sozinho.
         */
        _link.DesligarMotor();

        _cronometro.Restart();

        SegundosDecorridos    = 0;
        _ultimoSegundoTracado = -1;
    }

    /// <summary>
    /// Fecha a medição no instante que a norma manda e segue.
    /// </summary>
    private void RegistrarMedicao()
    {
        if (_amostra == null || _ensaio == null) return;

        _amostra.Registrar(new Medicao(
            NumeroMedicao,
            DateTime.Now,
            _estado.Forca,
            _estado.Temperatura,
            _estado.Umidade));

        // Basta uma medição sem travas para o ensaio inteiro sair marcado.
        if (_ajustes.SemTravas) _ensaio.MarcarSemTravas();

        // A amostra é o mesmo objeto, então trocá-la de valor não notifica: o
        // que mudou foi o conteúdo dela. Daí a notificação à mão do que
        // depende disso.
        OnPropertyChanged(nameof(AmostraAtual));
        OnPropertyChanged(nameof(TemParcial));
        OnPropertyChanged(nameof(MargemLinhaMedia));
        OnPropertyChanged(nameof(Fechadas));

        _cronometro.Stop();

        if (NumeroMedicao >= MedicoesPorAmostra)
        {
            Etapa = EtapaEnsaio.FimAmostra;

            // Guardado já, sem esperar o operador decidir se continua hoje. Se
            // o computador desligar agora, esta amostra não se perde.
            var falha = GuardarAndamento();

            if (falha.Length > 0)
                Mensagem = $"A amostra fechou, mas o andamento não foi guardado: {falha}";

            return;
        }

        // Entre uma medição e a seguinte não há intervenção: o motor
        // reposiciona e o tempo volta a correr.
        IniciarMedicao();
    }

    /// <summary>Grava as amostras fechadas na lista de andamento.</summary>
    /// <returns>Vazio se gravou; o motivo, se não.</returns>
    private string GuardarAndamento()
    {
        if (_ensaio == null) return "";

        var falha = EnsaiosAbertos.Salvar(_ensaio);

        if (falha.Length == 0) _amostrasGuardadas = _ensaio.AmostrasFechadas;

        return falha;
    }

    /// <summary>
    /// Roda uma vez o movimento do ensaio, para conferir o protetor.
    /// </summary>
    /// <remarks>
    /// É o mesmo vaivém da medição, entre as duas posições de trabalho e na
    /// velocidade de ensaio, mas sem cronômetro e sem registrar nada. Serve
    /// para o operador ver se o protetor aguenta o movimento antes de gastar
    /// 120 s descobrindo que ele caiu.
    ///
    /// Termina devolvendo o protetor ao prato, como o ciclo do ensaio, então a
    /// bancada fica na mesma geometria em que estava.
    /// </remarks>
    [RelayCommand]
    private void Testar()
    {
        if (!PodeTestar) return;

        Mensagem = "";

        _link.Ciclar(_estado.PosAfastada,
                     _estado.PosMedicao,
                     ciclos: 1,
                     pausaMs: _ajustes.PausaCicloMs,
                     passosPorSegundo: _ajustes.VelocidadeEnsaioSps);
    }

    /// <summary>
    /// O operador desiste da amostra em andamento.
    /// </summary>
    /// <remarks>
    /// A amostra é descartada inteira e recomeça pela primeira medição. As
    /// amostras já fechadas não são tocadas.
    /// </remarks>
    private void CancelarAmostra()
    {
        _link.CancelarRotina();
        _cronometro.Stop();

        if (_amostra != null && _ensaio != null)
            _ensaio.Amostras.Remove(_amostra);

        _amostra      = null;
        AmostraAtual  = null;
        NumeroMedicao = 0;

        // Se a interrupção tiver custado a referência, o autorreferenciamento
        // entra sozinho; senão, o eixo volta direto ao prato.
        IniciarPreparativos();

        Mensagem = $"Amostra {NumeroAmostra} descartada — recomeça pela primeira medição";
    }

    // ----- Retomada --------------------------------------------------------

    /// <summary>
    /// Retoma um ensaio da lista, na amostra seguinte à última fechada.
    /// </summary>
    /// <remarks>
    /// Os parâmetros vêm do arquivo, e não dos ajustes de hoje: as amostras
    /// que faltam seguem o procedimento das que já foram feitas.
    /// </remarks>
    private void ContinuarEnsaio(ResumoEnsaioAberto resumo)
    {
        if (!NaIdentificacao || !BancadaEmCondicao) return;

        var e = EnsaiosAbertos.Carregar(resumo.Caminho);

        if (e == null)
        {
            Interrupcao = "Não foi possível ler esse ensaio. O arquivo continua na pasta de ensaios em andamento.";
            AtualizarAbertos();
            return;
        }

        Interrupcao = "";
        Mensagem    = "";

        _ensaio            = e;
        _amostrasGuardadas = e.AmostrasFechadas;
        EnsaioSalvo        = false;

        Os       = e.Os;
        Operador = e.Operador;
        Modelo   = e.Modelo;
        Tipo     = e.Tipo;

        AmostraAtual  = null;
        NumeroMedicao = 0;

        // Todas as amostras fechadas e o ensaio ainda na lista: o programa foi
        // fechado entre a última amostra e o Salvar. Falta só salvar.
        if (e.AmostrasFechadas >= e.TotalAmostras)
        {
            NumeroAmostra = e.TotalAmostras;
            NotificarProcedimento();

            EnsaioFechado = e;
            Etapa         = EtapaEnsaio.FimEnsaio;
            return;
        }

        NumeroAmostra = e.AmostrasFechadas + 1;
        NotificarProcedimento();

        IniciarPreparativos();
    }

    private void DescartarEnsaio(ResumoEnsaioAberto resumo)
    {
        if (!NaIdentificacao) return;

        Mensagem = EnsaiosAbertos.Descartar(resumo.Caminho)
            ? $"OS {resumo.Os} retirada da lista — o arquivo foi para a pasta de descartados"
            : $"Não foi possível retirar a OS {resumo.Os} da lista";

        AtualizarAbertos();
    }

    /// <summary>
    /// Para o ensaio entre duas amostras, para continuar em outro dia.
    /// </summary>
    private void ContinuarOutroDia()
    {
        if (_ensaio == null) return;

        // Já foi guardado quando a amostra fechou. Guardar de novo é a segunda
        // chance de quem viu aquela gravação falhar — e descobrir agora que não
        // grava é melhor do que descobrir amanhã que não gravou.
        var falha = GuardarAndamento();

        if (falha.Length > 0)
        {
            Mensagem = $"Não foi possível guardar o ensaio: {falha}";
            return;
        }

        var resumo = $"OS {_ensaio.Os} guardada com {_ensaio.AmostrasFechadas} de "
                   + $"{_ensaio.TotalAmostras} amostras — continue pela lista";

        SairDoEnsaio(limparCampos: true);

        Mensagem = resumo;
    }

    // ----- Relógio ---------------------------------------------------------

    /// <summary>
    /// Um pulso do relógio, cinco vezes por segundo.
    /// </summary>
    private void Pulsar()
    {
        AtualizarConferencia();

        if (Preparando) { PulsarPreparativos(); return; }

        if (NoPreparo)  { EnviarAoPrato(); return; }

        if (!Medindo) return;

        if (_fase != Fase.Acomodando) { ConduzirReposicionamento(); return; }

        var decorrido = _cronometro.Elapsed.TotalSeconds;

        SegundosDecorridos = decorrido;

        // Uma amostra de força por segundo cheio, para a curva não depender da
        // taxa do temporizador.
        var segundo = (int)decorrido;

        if (segundo != _ultimoSegundoTracado)
        {
            _ultimoSegundoTracado = segundo;
            _amostradas.Add(_estado.Forca);

            Traco = Tracar();
        }

        if (decorrido >= TempoLeituraS) RegistrarMedicao();
    }

    private void AtualizarConferencia()
    {
        OnPropertyChanged(nameof(PodeAvancar));
        OnPropertyChanged(nameof(PodeTestar));
        OnPropertyChanged(nameof(BancadaEmCondicao));
        OnPropertyChanged(nameof(TextoImpedimento));
        OnPropertyChanged(nameof(TextoInstrucaoPreparo));
        OnPropertyChanged(nameof(LarguraProgresso));

        LiberarAbertos();
    }

    private IReadOnlyList<Barra> Tracar()
    {
        if (_amostradas.Count == 0) return Array.Empty<Barra>();

        var teto = Math.Max(_amostradas.Max(), 0.01) * 1.1;

        return _amostradas
            .Select(v => new Barra(Math.Clamp(v / teto, 0, 1) * Amostra.ALTURA_GRAFICO))
            .ToArray();
    }

    // ----- Avisos de fora --------------------------------------------------

    /// <summary>
    /// Chamado a cada pacote de telemetria.
    /// </summary>
    /// <remarks>
    /// Serve para saber quando o ciclo do motor terminou. A placa não anuncia o
    /// fim da rotina: ela reporta o estado dela a cada pacote, e o fim é a
    /// transição para parada. Por isso é preciso ter visto a rotina começar
    /// antes de aceitar que ela terminou — senão o primeiro pacote depois do
    /// comando, que ainda mostra a placa ociosa, passaria por fim de ciclo.
    /// </remarks>
    public void AoChegarTelemetria()
    {
        if (!Medindo) return;

        // A referência pode se perder no meio do ensaio: uma parada abrupta
        // basta. Daí em diante o eixo continua recebendo posições absolutas
        // que não correspondem mais ao mecanismo, e é assim que se força o
        // conjunto contra o prato da célula. Interromper aqui custa uma
        // amostra; não interromper custou um motor.
        /*
         * A falha precisa se repetir antes de derrubar a amostra.
         *
         * Interromper ao primeiro quadro ruim parece prudente e não é: o ensaio
         * inteiro leva mais de duas horas, e descartá-lo por 200 ms de leitura
         * estranha troca um risco remoto por um prejuízo certo.
         *
         * Isso não é hipótese. Com o enlace perdendo um pacote USB aqui e ali,
         * um quadro mutilado chegava com `refok` ausente — zero, na
         * desserialização — e a medição morria "sem motivo aparente", no meio,
         * com a bancada inteira funcionando. A soma de verificação já barra o
         * quadro mutilado; esta contagem cobre o que ela não alcança, que é a
         * leitura momentaneamente estranha mas íntegra.
         *
         * Três quadros são 600 ms. Uma referência de verdade perdida não volta
         * sozinha no quadro seguinte; um artefato de transmissão, sim.
         */
        if (!_estado.BancadaPreparada)
        {
            if (++_quadrosRuins < QUADROS_ATE_ABORTAR) return;

            // A escala vem primeiro porque é a falha que não se parece com
            // falha: o eixo obedece, a tela mostra números redondos, e só a
            // distância real está errada. As outras duas o operador percebe.
            AbortarPorFalha(
                _estado.EscalaSuspeita ? $"o driver saiu da escala — {_estado.TextoMicrostep}"
              : !_estado.PosicoesOk    ? "as posições de trabalho foram perdidas no meio da medição"
                                       : "o eixo perdeu a referência no meio da medição");
            return;
        }

        _quadrosRuins = 0;

        // O avanço da sequência acontece no relógio, e não aqui.
        //
        // Antes esta função fechava o reposicionamento por conta própria, para
        // reagir ao pacote em vez de esperar o próximo pulso. Agora há cinco
        // fases, uma delas sem movimento nenhum (a tara), e duas portas de
        // entrada para a mesma máquina acabariam executando a mesma transição
        // duas vezes. Os 200 ms do relógio são menos do que a latência do
        // próprio pacote.
        if (_fase != Fase.Acomodando) ConduzirReposicionamento();
    }

    /// <summary>A placa recusou um comando de movimento.</summary>
    /// <param name="comando">O comando recusado: mover, ciclar ou referenciar.</param>
    /// <param name="motivo">O motivo que a placa deu.</param>
    public void AoRecusarMovimento(string comando, string motivo)
    {
        if (Medindo)
        {
            AbortarPorFalha($"a placa recusou o movimento ({motivo})");
            return;
        }

        if (Preparando && comando == "referenciar")
        {
            AbandonarPreparativos($"A placa recusou o referenciamento: {motivo}.");
            return;
        }

        if (!NoPreparo) return;

        if (comando == "ciclar")
        {
            Mensagem = $"A placa recusou o teste: {motivo}";
            return;
        }

        if (comando != "mover") return;

        // O envio ao prato foi recusado. A causa comum é o eixo ainda
        // freando de um cancelamento; tenta de novo assim que ele parar, e
        // poucas vezes — uma recusa que se repete tem outra causa, e o
        // operador precisa ver qual.
        if (_tentativasPrato < TENTATIVAS_PRATO) _pratoPendente = true;
        else Mensagem = $"A placa não levou o eixo ao prato: {motivo}";
    }

    /// <summary>A placa avisou que a rotina em curso acabou.</summary>
    /// <remarks>
    /// Antes, um referenciamento que falhava só aparecia aqui pelo prazo: 45 s
    /// esperando, e então "passou de 45 s sem achar o fim de curso" — mesmo
    /// quando a placa tinha desistido no primeiro segundo por outro motivo,
    /// como o limiar alto demais. Agora a placa diz por que parou, e a
    /// operação volta à identificação com o motivo dela na tela.
    ///
    /// O sucesso não precisa de nada aqui: ele aparece na telemetria — origem
    /// de pé, eixo no prato — e o pulso do relógio já segue com isso.
    /// </remarks>
    public void AoTerminarRotina(bool ok, string motivo)
    {
        if (ok) return;

        if (Preparando && _preparativo == Preparativo.Referenciando)
        {
            AbandonarPreparativos($"O referenciamento parou: {motivo}.");
            return;
        }

        if (NoPreparo) Mensagem = $"O teste parou: {motivo}";
    }

    public void AoPerderPlaca()
    {
        if (Medindo) AbortarPorFalha("a placa desconectou no meio da medição");

        AtualizarConferencia();
    }

    /// <summary>
    /// Interrompe a amostra e diz por quê.
    /// </summary>
    /// <remarks>
    /// Uma medição interrompida não é aproveitada pela metade, e a amostra dela
    /// também não: as medições de uma amostra são seguidas, com o mesmo
    /// protetor montado. As amostras já fechadas, essas sim, ficam guardadas,
    /// e o ensaio continua pela lista.
    ///
    /// Volta à identificação, e não aos preparativos: uma amostra abortada por
    /// falha pode ter sido abortada justamente porque a bancada saiu de
    /// condição, e recomeçar sozinho esconderia isso.
    /// </remarks>
    private void AbortarPorFalha(string motivo)
    {
        _link.CancelarRotina();

        var numero    = NumeroAmostra;
        var guardadas = _amostrasGuardadas;

        SairDoEnsaio();

        Interrupcao = guardadas switch
        {
            0 => $"Amostra {numero} interrompida: {motivo}.",
            1 => $"Amostra {numero} interrompida: {motivo}. A amostra 1 está guardada — continue pela lista.",
            2 => $"Amostra {numero} interrompida: {motivo}. As amostras 1 e 2 estão guardadas — continue pela lista.",
            _ => $"Amostra {numero} interrompida: {motivo}. As amostras 1 a {guardadas} estão guardadas — continue pela lista.",
        };
    }

    // ----- Saída do ensaio -------------------------------------------------

    /// <summary>
    /// Deixa o ensaio em curso e volta à identificação.
    /// </summary>
    /// <remarks>
    /// O ensaio não se perde: o que já fechou está guardado e aparece na lista.
    /// Quando é esse o caso, OS e modelo são limpos, para o caminho óbvio ser o
    /// Continuar da lista — com a OS ainda escrita, Iniciar começaria por
    /// engano um ensaio novo, pela amostra 1. Sem amostra guardada não há o
    /// que continuar, e os campos ficam como estavam, para o operador corrigir
    /// o que precisar e iniciar de novo.
    /// </remarks>
    private void SairDoEnsaio(bool limparCampos = false)
    {
        var guardado = _ensaio != null && _amostrasGuardadas > 0;

        _cronometro.Stop();
        _cronoFase.Stop();
        _cronoPreparo.Stop();

        _preparativo   = Preparativo.Nenhum;
        _pratoPendente = false;

        _ensaio            = null;
        _amostra           = null;
        _amostrasGuardadas = 0;

        AmostraAtual  = null;
        EnsaioFechado = null;
        EnsaioSalvo   = false;
        NumeroAmostra = 1;
        NumeroMedicao = 0;

        if (limparCampos || guardado)
        {
            Os     = "";
            Modelo = "";
        }

        Etapa = EtapaEnsaio.Identificacao;

        NotificarPreparativo();
        NotificarProcedimento();
        AtualizarAbertos();
    }

    /// <summary>
    /// Avisa tudo o que depende do procedimento — vindo do ensaio aberto ou,
    /// sem ensaio, dos ajustes.
    /// </summary>
    private void NotificarProcedimento()
    {
        OnPropertyChanged(nameof(TextoAmostra));
        OnPropertyChanged(nameof(TextoMedicao));
        OnPropertyChanged(nameof(MarcasAmostra));
        OnPropertyChanged(nameof(MarcasMedicao));
        OnPropertyChanged(nameof(UltimaAmostra));
        OnPropertyChanged(nameof(AcaoPrincipal));
        OnPropertyChanged(nameof(AcaoSecundaria));
        OnPropertyChanged(nameof(TemAcaoSecundaria));
        OnPropertyChanged(nameof(TextoRestante));
        OnPropertyChanged(nameof(LarguraDecorrido));
        OnPropertyChanged(nameof(Fechadas));
    }

    // ----- Fecho -----------------------------------------------------------

    private void Salvar()
    {
        if (_ensaio == null) return;

        var (caminho, aviso) = _ensaio.Gravar(_ajustes.PastaSaida);

        // Caminho vazio significa que não gravou em lugar nenhum. O ensaio
        // continua aberto nesta tela e na lista, e tentar de novo depois de
        // apontar outra pasta ainda salva tudo.
        if (caminho.Length == 0)
        {
            Mensagem = aviso ?? "Não foi possível gravar o ensaio";
            return;
        }

        // Só agora sai da lista de andamento. Até o arquivo existir na pasta
        // de saída, o de andamento é a única cópia das medições.
        EnsaiosAbertos.Concluir(_ensaio);

        EnsaioSalvo = true;
        Mensagem    = aviso == null
            ? $"Ensaio gravado em {caminho}"
            : $"{aviso} Gravado em {caminho}";
    }

    private void Reiniciar() => SairDoEnsaio(limparCampos: true);
}
