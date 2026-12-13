using System;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PainelTeste.Modelo;
using PainelTeste.Protocol;

namespace PainelTeste.ViewModels;

/// <summary>
/// A tela de bancada: tudo que a placa reporta, e o controle direto do eixo.
/// </summary>
/// <remarks>
/// É o painel de diagnóstico, e existe para quando algo não bate. A tela de
/// operação mostra o que o ensaio precisa; esta mostra energia, barramento,
/// botões, driver, carga do StallGuard e deslocamento manual — coisas que o
/// operador não usa num dia normal e que são as primeiras a se olhar quando a
/// leitura fica estranha.
///
/// Toda entrada do operador vive aqui, separada do que a placa reporta, que
/// vive em <see cref="EstadoBancada"/>. Essa separação é a regra que mais custou
/// neste projeto: propriedade ligada a um controle e também escrita pela
/// telemetria tem dois donos, o operador arrasta, o próximo pacote sobrescreve,
/// e o controle volta sozinho.
/// </remarks>
public partial class BancadaViewModel : ObservableObject
{
    private readonly LinkSerial        _link;
    private readonly EstadoBancada     _estado;
    private readonly Ajustes           _ajustes;
    private readonly Action<string>    _avisar;
    private readonly ConexaoAutomatica _conexao;

    public EstadoBancada Estado     => _estado;
    public Ajustes       Parametros => _ajustes;

    public BancadaViewModel(LinkSerial link, EstadoBancada estado,
                            Ajustes ajustes, Action<string> avisar,
                            ConexaoAutomatica conexao)
    {
        _link    = link;
        _estado  = estado;
        _ajustes = ajustes;
        _avisar  = avisar;
        _conexao = conexao;

        _temporizadorLed.Tick += (_, _) =>
        {
            if (!_corPendente || !_estado.Conectado) return;

            _link.DefinirLed((byte)LedVermelho, (byte)LedVerde, (byte)LedAzul);
            _corPendente = false;
        };

        _temporizadorLed.Start();

        // O que esta tela calcula a partir da placa e dos ajustes precisa ser
        // avisado quando um dos dois muda. Sem isto, o botão Repetir nascia
        // desabilitado e continuava assim depois do referenciamento, até a
        // tela ser recriada pela troca de aba.
        _estado.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(EstadoBancada.PassosPorMm):
                    OnPropertyChanged(nameof(TextoPassoJog));
                    OnPropertyChanged(nameof(TextoVelocidadeJog));
                    OnPropertyChanged(nameof(TextoDestinoDigitado));
                    break;

                case nameof(EstadoBancada.PosicoesOk):
                case nameof(EstadoBancada.AfastadaMm):
                case nameof(EstadoBancada.MedicaoMm):
                case nameof(EstadoBancada.EixoConfiavel):
                    NotificarCiclagem();
                    break;
            }
        };

        _ajustes.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Ajustes.VelocidadeEnsaioMms)
                               or nameof(Ajustes.PausaCicloMs))
                NotificarCiclagem();
        };
    }

    // A corrente e o limiar sairam desta tela.
    //
    // Sao ajustes gravados, e esta tela e de teste e leitura. Foram para a de
    // ajustes, junto das demais propriedades do motor. O que sobrou aqui mexe o
    // eixo para conferir e nao guarda nada.

    [RelayCommand]
    private void TestarDriver() => _link.TestarDriver();

    // ----- Deslocamento manual ---------------------------------------------
    //
    // Em milímetros, como as posições de trabalho e as velocidades dos ajustes.
    // Era em passos, a única tela do programa que ainda pedia passos — e 200
    // passos não dizem a ninguém quanto o eixo anda. O equivalente em passos
    // fica ao lado de cada campo, para quem confere contra a telemetria.

    /// <summary>Deslocamento de cada toque nos botões de avanço e recuo, em mm.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoPassoJog))]
    private double _passoJogMm = 0.5;

    /// <summary>
    /// Velocidade dos deslocamentos manuais, em mm/s.
    /// </summary>
    /// <remarks>
    /// Separada da velocidade de busca do batente de propósito: a carga do
    /// StallGuard depende da velocidade, então medir numa e referenciar em
    /// outra não funciona.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoVelocidadeJog))]
    private double _velocidadeJogMms = 0.5;

    /// <summary>Destino digitado para o movimento absoluto, em mm da origem.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoDestinoDigitado))]
    private double _destinoDigitadoMm;

    private int EmPassos(double mm) => (int)Math.Round(mm * _estado.PassosPorMm);

    private int PassosJog     => EmPassos(PassoJogMm);
    private int PassosPorSJog => EmPassos(VelocidadeJogMms);

    public string TextoPassoJog        => $"= {PassosJog:N0} passos";
    public string TextoVelocidadeJog   => $"= {PassosPorSJog:N0} passos/s";
    public string TextoDestinoDigitado => $"= {EmPassos(DestinoDigitadoMm):N0} passos";

    /// <summary>Confere o que vale para os três movimentos manuais.</summary>
    private bool JogValido()
    {
        if (PassosPorSJog < 1)
        {
            _avisar("Velocidade menor que um passo por segundo");
            return false;
        }

        return true;
    }

    [RelayCommand] private void Avancar() => Andar(+1);
    [RelayCommand] private void Recuar()  => Andar(-1);

    private void Andar(int sentido)
    {
        if (!JogValido()) return;

        if (PassosJog < 1)
        {
            _avisar("Passo menor que um micropasso");
            return;
        }

        _link.Mover(sentido * PassosJog, PassosPorSJog);
    }

    [RelayCommand]
    private void IrPara()
    {
        if (JogValido()) _link.MoverPara(EmPassos(DestinoDigitadoMm), PassosPorSJog);
    }

    [RelayCommand]
    private void Voltar0()
    {
        if (JogValido()) _link.MoverPara(0, PassosPorSJog);
    }

    /// <summary>
    /// Interrompe o movimento mantendo o eixo energizado.
    /// </summary>
    /// <remarks>
    /// Parar não é o mesmo que desligar. A frenagem com rampa preserva a
    /// referência, porque os passos que ela consome continuam sendo contados.
    /// </remarks>
    [RelayCommand] private void PararEixo() => _link.Parar();

    // Não há mais "Travar". Manter o motor energizado parado não serve a nada
    // nesta bancada — o fuso autotravante segura o mecanismo sozinho — e é
    // justamente o que faz a força no visor andar sem motivo.

    /// <summary>
    /// Corta o movimento e desenergiza as bobinas.
    /// </summary>
    /// <remarks>
    /// É a parada de segurança. Com o eixo parado não custa a referência — o
    /// fuso é autotravante —; em movimento, custa, e a placa marca isso.
    /// </remarks>
    [RelayCommand] private void DesligarMotor() => _link.DesligarMotor();

    // ----- Repetir o movimento do ensaio -----------------------------------
    //
    // Um botão, e só.
    //
    // Havia aqui início, fim, repetições e pausa, em quatro caixas. Era repetir
    // na tela números que já vivem gravados na placa, com a chance de os dois
    // discordarem — e conferir o deslocamento com parâmetros diferentes dos do
    // ensaio não confere coisa nenhuma.
    //
    // Agora repete exatamente o movimento que o ensaio faz, entre as duas
    // posições de trabalho e na velocidade de ensaio. A única escolha é quantas
    // vezes.

    /// <summary>Quantas idas e voltas o botão de conferência executa.</summary>
    [ObservableProperty] private double _ciclosDesejados = 5;

    /// <summary>A placa sabe entre que posições ciclar, e onde está o zero.</summary>
    public bool PodeCiclar => _estado.PosicoesOk && _estado.EixoConfiavel;

    // A frase "vai e volta entre ... a ... mm/s" virou três linhas, e o motivo
    // de o botão estar desabilitado ganhou uma linha própria.

    public string TextoCicloEntre => _estado.PosicoesOk
        ? $"{_estado.AfastadaMm:N2} e {_estado.MedicaoMm:N2} mm"
        : "posições não gravadas";

    public string TextoCicloVelocidade => $"{_ajustes.VelocidadeEnsaioMms:N2} mm/s";

    public string TextoCicloPausa => $"{_ajustes.PausaCicloMs:N0} ms";

    public string TextoCicloSituacao =>
        !_estado.PosicoesOk    ? "falta gravar as posições, em Ajustes"
      : !_estado.EixoConfiavel ? "falta a origem: referencie em Ajustes"
      :                          "pronto";

    private void NotificarCiclagem()
    {
        OnPropertyChanged(nameof(PodeCiclar));
        OnPropertyChanged(nameof(TextoCicloEntre));
        OnPropertyChanged(nameof(TextoCicloVelocidade));
        OnPropertyChanged(nameof(TextoCicloPausa));
        OnPropertyChanged(nameof(TextoCicloSituacao));
    }

    [RelayCommand]
    private void RepetirMovimento()
    {
        if (!PodeCiclar)
        {
            _avisar(TextoCicloSituacao);
            return;
        }

        // Mesma ordem do ensaio: afasta primeiro, devolve por último.
        _link.Ciclar(_estado.PosAfastada,
                     _estado.PosMedicao,
                     (int)CiclosDesejados,
                     _ajustes.PausaCicloMs,
                     _ajustes.VelocidadeEnsaioSps);
    }

    [RelayCommand] private void CancelarRotina() => _link.CancelarRotina();

    // ----- Botões de ação da placa -----------------------------------------

    [RelayCommand] private void ZerarContagemBotoes() => _link.ZerarContagemBotoes();

    // ----- A porta ---------------------------------------------------------

    /// <summary>A porta foi solta para gravar firmware.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoBotaoPorta))]
    private bool _portaLiberada;

    public string TextoBotaoPorta => PortaLiberada ? "Voltar a conectar" : "Liberar a porta";

    /// <summary>
    /// Solta a USB para o gravador de firmware, ou volta a conectar.
    /// </summary>
    /// <remarks>
    /// A conexão é automática, e por isso mesmo precisa de um jeito de ficar
    /// quieta: sem ele, gravar o firmware com o programa aberto não funciona —
    /// a porta estaria tomada, e a busca a tomaria de novo a cada reinício do
    /// chip durante a gravação.
    /// </remarks>
    [RelayCommand]
    private void AlternarPorta()
    {
        if (PortaLiberada)
        {
            _conexao.Retomar();
            PortaLiberada = false;
            _avisar("Procurando a placa de novo");
        }
        else
        {
            _conexao.Pausar();
            PortaLiberada = true;
            _avisar("Porta liberada: pode gravar o firmware");
        }
    }

    // ----- LED de status ---------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CorAtual))]
    private double _ledVermelho;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CorAtual))]
    private double _ledVerde;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CorAtual))]
    private double _ledAzul;

    /// <summary>
    /// Amostra da cor selecionada, exibida ao lado das barras.
    /// </summary>
    /// <remarks>
    /// Mostra a cor mesmo sem placa conectada, o que permite escolher o tom
    /// antes de conectar.
    /// </remarks>
    public IBrush CorAtual => new SolidColorBrush(
        Color.FromRgb((byte)LedVermelho, (byte)LedVerde, (byte)LedAzul));

    // As barras aplicam a cor enquanto são arrastadas. Enviar a cada movimento
    // produziria centenas de mensagens por segundo e congestionaria a serial,
    // por isso os envios são agrupados: o valor mais recente vai a cada ciclo
    // do temporizador, e os intermediários são descartados.
    private readonly DispatcherTimer _temporizadorLed = new()
    {
        Interval = TimeSpan.FromMilliseconds(50)
    };

    private bool _corPendente;

    partial void OnLedVermelhoChanged(double value) => _corPendente = true;
    partial void OnLedVerdeChanged(double value)    => _corPendente = true;
    partial void OnLedAzulChanged(double value)     => _corPendente = true;

    [RelayCommand]
    private void ApagarLed()
    {
        LedVermelho = LedVerde = LedAzul = 0;

        // Envio imediato, sem esperar o ciclo do temporizador: apagar é uma
        // ação explícita e deve ter resposta instantânea.
        _corPendente = false;
        _link.DefinirLed(0, 0, 0);
    }

    /// <summary>Sincroniza a placa com o que está na tela, ao conectar.</summary>
    public void AoConectar() => _corPendente = true;
}
