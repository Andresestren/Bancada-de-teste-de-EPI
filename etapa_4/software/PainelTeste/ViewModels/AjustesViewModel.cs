using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PainelTeste.Modelo;
using PainelTeste.Protocol;

namespace PainelTeste.ViewModels;

/// <summary>
/// A tela de ajustes: o que se configura, e só isso.
/// </summary>
/// <remarks>
/// A divisão com a tela de bancada é por natureza, não por assunto. Aqui mora o
/// que se ajusta e fica gravado; lá mora o que se observa e o que se testa. Um
/// controle que muda um valor guardado não pertence à bancada, e um botão que
/// só mexe o eixo para conferir não pertence aqui.
///
/// O que é gravado divide-se em dois destinos, e cada painel diz qual é o seu:
///
///   NA PLACA   calibração da célula, sentido de avanço, as duas posições de
///              trabalho, as duas correntes e o limiar do batente. Tudo isso é
///              propriedade deste equipamento: muda se a bancada for desmontada
///              ou o motor trocado, e não de um ensaio para outro. Sobrevive a
///              regravar o firmware e a trocar de computador.
///
///   NO PC      o procedimento do ensaio e a pasta de saída. São escolhas de
///              quem opera, não medidas do mecanismo.
/// </remarks>
public partial class AjustesViewModel : ObservableObject
{
    private readonly LinkSerial     _link;
    private readonly EstadoBancada  _estado;
    private readonly Ajustes        _ajustes;
    private readonly Action<string> _avisar;

    public EstadoBancada Estado     => _estado;
    public Ajustes       Parametros => _ajustes;

    /// <summary>
    /// Abre o seletor de pasta do sistema.
    /// </summary>
    /// <remarks>
    /// Preenchido pela janela, que é quem alcança o seletor do sistema. O
    /// ViewModel não conhece janela nenhuma, o que o mantém exercitável sem
    /// abrir interface.
    /// </remarks>
    public Func<Task<string?>>? PedirPasta { get; set; }

    public AjustesViewModel(LinkSerial link, EstadoBancada estado,
                            Ajustes ajustes, Action<string> avisar)
    {
        _link    = link;
        _estado  = estado;
        _ajustes = ajustes;
        _avisar  = avisar;

        _ajustes.PropertyChanged += (_, _) => Alterado = true;

        // As escolhas do operador comparam-se com o que a placa confirma, então
        // mudança de qualquer um dos dois lados altera as pendências.
        _estado.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(EstadoBancada.CorrenteAplicada):
                    OnPropertyChanged(nameof(CorrenteOperacaoPendente));
                    break;

                case nameof(EstadoBancada.CorrenteReferencia):
                    OnPropertyChanged(nameof(CorrenteReferenciaPendente));
                    break;

                case nameof(EstadoBancada.CargaLimiar):
                    OnPropertyChanged(nameof(LimiarPendente));
                    break;

                case nameof(EstadoBancada.CargaLivre):
                    OnPropertyChanged(nameof(TextoFolgaDesejada));
                    OnPropertyChanged(nameof(FolgaDesejadaImpossivel));
                    break;

                case nameof(EstadoBancada.PosicoesOk):
                case nameof(EstadoBancada.AfastadaMm):
                case nameof(EstadoBancada.MedicaoMm):
                    OnPropertyChanged(nameof(AfastadaPendente));
                    OnPropertyChanged(nameof(MedicaoPendente));
                    break;

                case nameof(EstadoBancada.CursoMm):
                    OnPropertyChanged(nameof(PosicoesCoerentes));
                    OnPropertyChanged(nameof(TextoCursoCiclo));
                    break;
            }
        };
    }

    /// <summary>Há edição não gravada no arquivo do PC.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoGravacao))]
    private bool _alterado;

    public string TextoGravacao => Alterado
        ? "Há ajustes do PC editados e não gravados"
        : $"Gravados em {Ajustes.Caminho}";

    /// <summary>
    /// Copia da placa o que ela já tem gravado, para os campos nascerem certos.
    /// </summary>
    /// <remarks>
    /// Sincronização de uma vez só, ao conectar — e não ligação contínua. Os
    /// campos daqui são escolha do operador: se a telemetria os reescrevesse a
    /// cada pacote, qualquer digitação seria desfeita no meio.
    /// </remarks>
    public void SincronizarComPlaca()
    {
        CorrenteOperacaoDesejada   = _estado.CorrenteAplicada;
        CorrenteReferenciaDesejada = _estado.CorrenteReferencia;
        LimiarDesejado             = _estado.CargaLimiar;

        if (_estado.PosicoesOk)
        {
            AfastadaDigitadaMm = Math.Round(_estado.AfastadaMm, 2);
            MedicaoDigitadaMm  = Math.Round(_estado.MedicaoMm, 2);
        }
    }

    // ----- Calibração da célula --------------------------------------------

    /// <summary>Registra o zero da célula de carga com a bancada descarregada.</summary>
    [RelayCommand]
    private void Tarar() => _link.Tarar();

    /// <summary>
    /// Aplica a massa de referência apoiada na bancada como segundo ponto.
    /// </summary>
    /// <remarks>
    /// A calibração fica na memória não volátil da placa e sobrevive a regravar
    /// o firmware, porque é propriedade daquela célula com aquela placa — não do
    /// programa. Cada placa tem a sua.
    /// </remarks>
    [RelayCommand]
    private void Calibrar()
    {
        if (_ajustes.MassaReferencia <= 0)
        {
            _avisar("Informe a massa de referência em gramas");
            return;
        }

        _link.Calibrar(_ajustes.MassaReferencia);
    }

    [RelayCommand]
    private void LimparCalibracao() => _link.LimparCalibracao();

    // ----- Referenciamento -------------------------------------------------

    /// <summary>
    /// Manda a placa procurar o batente e marcar a origem ali.
    /// </summary>
    /// <remarks>
    /// Isto move o eixo. Ele gira sempre para o mesmo lado, aquele em que a
    /// castanha vai contra o corpo do motor, com corrente reduzida, até o driver
    /// detectar o travamento. Afasta um pouco e marca o zero no ponto afastado.
    ///
    /// É a única referência de posição desta bancada, e o conjunto é
    /// auto-travante — o ângulo de hélice do fuso T8 fica abaixo do ângulo de
    /// atrito —, então não dá para posicionar o anteparo de deslocamento com a mão. O
    /// referenciamento automático não é conveniência: é o único jeito de
    /// estabelecer a origem.
    ///
    /// Não confere o limiar antes de mandar. Conferia, pela carga de repouso da
    /// última medição — e bastava uma medição baixa para o botão passar a
    /// recusar todo referenciamento dali em diante, sem nunca medir de novo.
    /// É o candidato mais forte ao "fica tudo travado" relatado na bancada. A
    /// placa já faz a mesma conferência com a carga medida na hora, a cada
    /// tentativa, e avisa o motivo se recusar.
    /// </remarks>
    [RelayCommand]
    private void Referenciar()
    {
        _ajustes.Referenciar(_link);

        _avisar($"Procurando o batente a {_ajustes.VelocidadeReferenciaMms:N2} mm/s, com corrente reduzida");
    }

    /// <summary>Interrompe a rotina em curso.</summary>
    [RelayCommand]
    private void CancelarRotina() => _link.CancelarRotina();

    /// <summary>
    /// Adota a posição atual como origem, sem mover nada.
    /// </summary>
    /// <remarks>
    /// Saída para quando o referenciamento não puder rodar. Quem garante que o
    /// eixo está na origem é o operador, não a placa — e por isso a placa
    /// esquece as duas posições de trabalho junto: elas eram contadas da origem
    /// anterior, e com outra origem apontam para outros pontos do mecanismo.
    /// </remarks>
    [RelayCommand]
    private void DefinirZero() => _link.DefinirZero();

    /// <summary>
    /// Pede à placa que troque o lado para o qual o avanço gira.
    /// </summary>
    /// <remarks>
    /// Qual lado o eixo anda com deslocamento positivo depende de como as
    /// bobinas chegam ao driver, o que nenhum software descobre sozinho.
    /// Determinado uma vez na bancada, o ajuste fica gravado na placa.
    ///
    /// O valor enviado vem do estado da placa, não de um controle da tela que o
    /// próprio clique já teria alterado.
    /// </remarks>
    [RelayCommand]
    private void AlternarSentido() => _link.DefinirSentido(!_estado.SentidoInvertido);

    // ----- As duas posições de trabalho ------------------------------------

    /// <summary>Onde o anteparo de deslocamento fica longe do prato, em mm da origem.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PosicoesCoerentes))]
    [NotifyPropertyChangedFor(nameof(AfastadaPendente))]
    [NotifyPropertyChangedFor(nameof(TextoCursoCiclo))]
    private double _afastadaDigitadaMm = 10;

    /// <summary>Onde o protetor é solto sobre o prato, em mm da origem.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PosicoesCoerentes))]
    [NotifyPropertyChangedFor(nameof(MedicaoPendente))]
    [NotifyPropertyChangedFor(nameof(TextoCursoCiclo))]
    private double _medicaoDigitadaMm = 25;

    /// <summary>
    /// Os dois valores fazem sentido um em relação ao outro.
    /// </summary>
    /// <remarks>
    /// A origem é o batente do motor, e é dali que o eixo caminha em direção ao
    /// prato — então a posição de medição fica mais longe da origem que a
    /// afastada. Invertidas, o ciclo do ensaio andaria ao contrário.
    /// </remarks>
    public bool PosicoesCoerentes =>
        AfastadaDigitadaMm >= 0
        && MedicaoDigitadaMm > AfastadaDigitadaMm + 0.5
        && MedicaoDigitadaMm <= _estado.CursoMm;

    /// <summary>
    /// Quanto o eixo anda entre as duas posições, ou o que impede a gravação.
    /// </summary>
    /// <remarks>
    /// Ocupa a linha "curso do ciclo". Era uma frase solta embaixo dos campos,
    /// que trocava de lugar com um quadro de aviso conforme o caso.
    /// </remarks>
    public string TextoCursoCiclo =>
        AfastadaDigitadaMm < 0                        ? "a afastada não pode ser negativa"
      : MedicaoDigitadaMm <= AfastadaDigitadaMm + 0.5 ? "a de medição precisa passar a afastada"
      : MedicaoDigitadaMm > _estado.CursoMm           ? $"a de medição passa do fuso ({_estado.CursoMm:N0} mm)"
      :                                                 $"{MedicaoDigitadaMm - AfastadaDigitadaMm:N2} mm";

    // O que está na tela difere do que a placa tem gravado, campo a campo. A
    // tela marca o valor da placa que difere, no lugar da frase "a tela difere
    // do que a placa tem gravado", que não dizia qual dos dois.
    public bool AfastadaPendente =>
        !_estado.PosicoesOk || Math.Abs(AfastadaDigitadaMm - _estado.AfastadaMm) > 0.005;

    public bool MedicaoPendente =>
        !_estado.PosicoesOk || Math.Abs(MedicaoDigitadaMm - _estado.MedicaoMm) > 0.005;

    /// <summary>
    /// Grava as duas posições na memória da placa.
    /// </summary>
    /// <remarks>
    /// A de medição vira também o limite de curso: além dela o eixo não tem o
    /// que fazer, e passar dali seria ir contra a célula.
    /// </remarks>
    [RelayCommand]
    private void GravarPosicoes()
    {
        if (!PosicoesCoerentes)
        {
            _avisar($"Posições não gravadas: {TextoCursoCiclo}");
            return;
        }

        _link.DefinirPosicoes(AfastadaDigitadaMm, MedicaoDigitadaMm);
    }

    [RelayCommand]
    private void LimparPosicoes() => _link.LimparPosicoes();

    // ----- Motor -----------------------------------------------------------

    /// <summary>
    /// Corrente das bobinas durante o ensaio, em miliamperes.
    /// </summary>
    /// <remarks>
    /// Abaixo de 250 mA o motor escorrega sem vencer o protetor, o que foi
    /// medido na bancada. Os 600 mA dão cerca de 83 N de força axial, com
    /// margem sobre os 40 N do ensaio.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CorrenteOperacaoPendente))]
    private double _correnteOperacaoDesejada = 400;

    public bool CorrenteOperacaoPendente =>
        (int)CorrenteOperacaoDesejada != _estado.CorrenteAplicada;

    [RelayCommand]
    private void AplicarCorrenteOperacao()
        => _link.DefinirCorrente((int)CorrenteOperacaoDesejada);

    /// <summary>
    /// Corrente durante a busca do batente, em miliamperes.
    /// </summary>
    /// <remarks>
    /// Mais baixa que a de trabalho, por dois motivos que apontam na mesma
    /// direção: encostar no batente com pouco torque não machuca o mecanismo, e
    /// o StallGuard fica mais sensível porque o motor cede mais cedo.
    ///
    /// Mexer nela muda a carga de repouso, então o limiar medido deixa de valer
    /// e precisa ser remedido.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CorrenteReferenciaPendente))]
    private double _correnteReferenciaDesejada = 300;

    public bool CorrenteReferenciaPendente =>
        (int)CorrenteReferenciaDesejada != _estado.CorrenteReferencia;

    [RelayCommand]
    private void AplicarCorrenteReferencia()
        => _link.DefinirCorrenteReferencia((int)CorrenteReferenciaDesejada);

    /// <summary>
    /// Limiar de disparo do batente.
    /// </summary>
    /// <remarks>
    /// O chip compara a carga com o DOBRO deste valor, e o ponto de disparo
    /// precisa cair entre a carga travada e a carga de repouso. Medido nesta
    /// bancada: repouso 80, limiar 25, disparo em 50, travamento em 48.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LimiarPendente))]
    [NotifyPropertyChangedFor(nameof(DisparoDesejado))]
    [NotifyPropertyChangedFor(nameof(TextoFolgaDesejada))]
    [NotifyPropertyChangedFor(nameof(FolgaDesejadaImpossivel))]
    private double _limiarDesejado = 25;

    public bool LimiarPendente => (int)LimiarDesejado != _estado.CargaLimiar;

    // A mesma conta da placa, feita com o limiar da tela: quem digita vê o
    // disparo e a folga antes de aplicar, e não depois de o referenciamento
    // ser recusado.
    public int DisparoDesejado => (int)LimiarDesejado * 2;

    public string TextoFolgaDesejada => _estado.TemCargaLivre
        ? $"{_estado.CargaLivre - DisparoDesejado}"
        : "—";

    public bool FolgaDesejadaImpossivel =>
        _estado.TemCargaLivre && DisparoDesejado >= _estado.CargaLivre;

    [RelayCommand]
    private void AplicarLimiar() => _link.DefinirLimiarCarga((int)LimiarDesejado);

    /// <summary>
    /// Adota um limiar a partir da carga de repouso que a placa mediu.
    /// </summary>
    /// <remarks>
    /// Dois quintos da carga de repouso põem o disparo a 80 % dela: abaixo da
    /// oscilação normal do eixo girando solto, e acima do valor que um
    /// travamento costuma atingir.
    /// </remarks>
    [RelayCommand]
    private void SugerirLimiar()
    {
        if (!_estado.TemCargaLivre)
        {
            _avisar("Referencie uma vez para a placa medir a carga de repouso");
            return;
        }

        LimiarDesejado = Math.Clamp(_estado.CargaLivre * 2 / 5.0, 1, 255);
        _link.DefinirLimiarCarga((int)LimiarDesejado);
    }

    // ----- Saída dos dados -------------------------------------------------

    [RelayCommand]
    private async Task EscolherPasta()
    {
        if (PedirPasta == null) return;

        var escolhida = await PedirPasta();

        if (!string.IsNullOrWhiteSpace(escolhida))
        {
            _ajustes.PastaSaida = escolhida;
            _avisar($"Ensaios passam a ser gravados em {escolhida}");
        }
    }

    // ----- Gravação dos ajustes do PC --------------------------------------

    [RelayCommand]
    private void GravarAjustes()
    {
        var falha = _ajustes.Gravar();

        if (falha == null)
        {
            Alterado = false;
            _avisar($"Ajustes gravados em {Ajustes.Caminho}");
        }
        else
        {
            _avisar($"Não foi possível gravar os ajustes: {falha}");
        }
    }

    /// <summary>Desfaz as edições do arquivo do PC relendo-o por cima.</summary>
    [RelayCommand]
    private void DescartarAjustes()
    {
        _ajustes.CopiarDe(Modelo.Ajustes.Carregar());
        Alterado = false;

        _avisar("Edições descartadas");
    }
}
