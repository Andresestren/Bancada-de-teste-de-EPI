#pragma once

#include <cstdint>

#include "driver/uart.h"

#include "io.hpp"
#include "tmc2209_uart.hpp"

/**
 * @brief Configuracao do TMC2209 pela UART de fio unico.
 *
 * O driver opera em StealthChop2, fixado pelo pino SPREAD aterrado. O endereco
 * UART e 0, fixado pelos pinos MS1_AD0 e MS2_AD1 aterrados. A topologia e de
 * fio unico: o RX do microcontrolador liga direto ao barramento e o TX passa
 * por um resistor de 1 kOhm, o que evita curto logico quando os dois lados
 * transmitem ao mesmo tempo.
 *
 * O movimento nao passa por aqui — ele sai pelos pinos STEP e DIR, conduzidos
 * pela classe Eixo. Esta classe cuida do que so a UART alcanca: a corrente das
 * bobinas, a leitura de carga e o estado de falha do chip.
 *
 * ---
 *
 * Sobre a corrente:
 *
 * O divisor analogico de VREF impoe o teto; a UART so reduz a partir dele.
 * Reduzir e a protecao do mecanismo enquanto o curso nao e conhecido: com
 * corrente baixa o motor escorrega e chia ao encostar em algo, em vez de
 * forcar o conjunto ate deformar um acoplamento ou arrancar um fuso.
 *
 * ---
 *
 * Sobre a deteccao de batente:
 *
 * O StallGuard4 mede a forca contraeletromotriz do motor. Girando livre, o
 * rotor acompanha de perto o campo das bobinas e essa tensao e alta; encostado
 * num batente, o rotor para enquanto o campo segue avancando, e ela desaparece.
 * O chip publica isso em SG_RESULT, um numero de 0 a 510 que CAI conforme o
 * esforco aumenta.
 *
 * Tres parametros governam o recurso:
 *
 *   SG_RESULT   leitura de carga, de 0 a 510. Cai quando o esforco sobe.
 *   SGTHRS      limiar. O pino DIAG sobe quando SG_RESULT fica abaixo do
 *               DOBRO deste valor — o fator dois e do chip, nao um descuido.
 *   TCOOLTHRS   periodo maximo entre passos para o recurso valer. Como periodo
 *               e o inverso de velocidade, ele precisa ficar ACIMA do TSTEP
 *               observado na velocidade de referenciamento; devagar demais, a
 *               forca contraeletromotriz nao tem resolucao e o chip desliga a
 *               medicao.
 *
 * O limiar nao e universal: depende do motor, da corrente, da velocidade e do
 * atrito do mecanismo. Trocar qualquer um deles muda o valor, e por isso a
 * interface expoe SG_RESULT ao vivo — calibrar as cegas nao funciona.
 *
 * Este recurso serve a um unico ponto do curso: o batente rigido do lado do
 * motor, onde encostar nao danifica nada. O outro extremo e definido por
 * posicao, em passos, a partir do zero que o referenciamento estabelece.
 */
class TMCDriver
{
  public:
    /// Resistor de sense da placa, em ohms.
    static constexpr float R_SENSE = 0.11f;

    /// Endereco no barramento, fixado em 0 por MS1_AD0 e MS2_AD1 aterrados.
    static constexpr uint8_t ENDERECO = 0b00;

    /// Corrente maxima permitida pelo divisor analogico de VREF, em mA.
    static constexpr uint16_t CORRENTE_MAXIMA_MA = 1170;

    /**
     * @brief Corrente adotada na inicializacao, em miliamperes.
     *
     * Deliberadamente baixa. A placa liga sem saber onde o mecanismo esta nem
     * ate onde ele pode ir, e um primeiro movimento no sentido errado e um
     * acidente barato de evitar: com esta corrente o motor perde passo antes
     * de forcar o conjunto. Subir e uma decisao do operador, depois que o
     * curso estiver conhecido.
     */
    static constexpr uint16_t CORRENTE_PADRAO_MA = 400;

    /**
     * @brief Corrente usada durante o referenciamento, em miliamperes.
     *
     * Mais baixa que a de trabalho, e por dois motivos que apontam na mesma
     * direcao. Encostar no batente com pouco torque nao machuca o mecanismo; e
     * o StallGuard fica mais sensivel, porque o motor cede mais cedo e a queda
     * na leitura de carga aparece antes.
     *
     * Nao confundir com a corrente de ensaio: empurrar o protetor exige bem
     * mais que isto, e e por isso que as duas sao parametros separados.
     */
    static constexpr uint16_t CORRENTE_REFERENCIA_MA = 300;

    /// @return Corrente que o referenciamento usa agora, em miliamperes.
    uint16_t corrente_referencia(void) const { return corrente_ref_ma_; }

    /**
     * @brief Ajusta a corrente do referenciamento.
     *
     * Ajuste de bancada, nao de ensaio: depende do atrito deste mecanismo, e
     * mexer nela muda a carga de repouso do StallGuard — logo o limiar medido
     * deixa de valer e precisa ser remedido.
     *
     * @return Valor efetivamente adotado, apos o limite.
     */
    uint16_t set_corrente_referencia(uint16_t ma);

    /**
     * @param porta    UART ja dedicada ao barramento do driver.
     * @param pin_rx   Pino de recepcao.
     * @param pin_tx   Pino de transmissao.
     * @param pin_diag Pino de diagnostico do chip.
     */
    TMCDriver(uart_port_t porta, uint8_t pin_rx, uint8_t pin_tx, uint8_t pin_diag);

    /**
     * @brief Divisao de microstep que esta bancada exige.
     *
     * Tem que bater com Eixo::MICROSTEP, e um static_assert em main.cpp cobra
     * isso em tempo de compilacao. Os dois juntos definem a escala do eixo: a
     * conta de passos por milimetro so vale se o chip estiver realmente nesta
     * divisao.
     */
    static constexpr uint8_t MICROSTEP_ALVO = 16;

    /**
     * @brief Abre a UART e configura o chip, conferindo o que escreveu.
     *
     * @return Falso se nao houve resposta no endereco configurado.
     */
    bool begin(void);

    /**
     * @brief Divisao de microstep LIDA DE VOLTA do chip.
     *
     * Nao e o que o firmware pediu: e o que o chip confirma estar usando.
     *
     * @return Divisao em vigor, ou zero se a leitura nao passou no CRC.
     */
    uint16_t microstep(void) const { return microstep_; }

    /**
     * @brief Diz se o chip confirmou a divisao pedida.
     *
     * Falso aqui significa que a bancada esta medindo distancia na escala
     * errada, e nenhum ensaio vale enquanto for assim.
     */
    bool microstep_ok(void) const { return microstep_ok_; }

    /**
     * @brief Tentativas gastas na ultima configuracao.
     *
     * Mais de uma significa que o barramento perdeu quadro e a escrita teve
     * que ser repetida. Vale olhar: e o aviso antecipado de uma fiacao ruim.
     */
    uint8_t tentativas_config(void) const { return tentativas_config_; }

    /**
     * @brief Reescreve a configuracao e confere, ate conseguir.
     *
     * Pode ser chamada a qualquer momento para recuperar o chip depois de uma
     * perturbacao no barramento.
     *
     * @return Verdadeiro se a leitura de volta confirmou tudo.
     */
    bool reconfigurar(void);

    /**
     * @brief Confere se a comunicacao continua viva.
     *
     * @return Verdadeiro se a resposta for coerente.
     */
    bool testar_comunicacao(void);

    /// @return Verdadeiro se o chip respondeu na ultima verificacao.
    bool presente(void) const { return presente_; }

    /**
     * @brief Versao do silicio lida do registrador de entrada.
     *
     * Serve para diagnostico. Nao e criterio de presenca: um valor diferente
     * do esperado faria o driver ser dado como ausente mesmo funcionando.
     */
    uint8_t versao(void) const { return versao_; }

    /**
     * @brief Ajusta a corrente de regime das bobinas.
     *
     * @param ma Corrente eficaz em miliamperes, limitada ao teto analogico.
     */
    void set_corrente(uint16_t ma);

    uint16_t corrente(void) const { return corrente_ma_; }

    /**
     * @brief Le o valor de carga apurado pelo StallGuard.
     *
     * Leituras corrompidas sao descartadas e o ultimo valor bom permanece.
     * A biblioteca devolve zero quando o CRC do quadro nao confere, e esse
     * zero e indistinguivel de uma carga real de zero: na tela aparecia como
     * a leitura caindo a zero e voltando sozinha, o que nao e o StallGuard
     * oscilando, e sim um quadro perdido no barramento de fio unico.
     *
     * @return Valor de 0 a 510. CAI conforme o esforco mecanico aumenta.
     */
    uint16_t sg_result(void);

    /**
     * @brief Quadros descartados por erro de verificacao.
     *
     * Subindo depressa, ha ruido no barramento — tipicamente do proprio motor
     * chaveando corrente perto da linha de dados.
     */
    uint32_t erros_leitura(void) const { return erros_leitura_; }

    /**
     * @brief Define o limiar de disparo do StallGuard.
     *
     * O pino DIAG sobe quando SG_RESULT cai abaixo do DOBRO deste valor.
     *
     * @param valor De 0 a 255.
     */
    void set_sgthrs(uint8_t valor);

    uint8_t sgthrs(void) const { return sgthrs_; }

    /**
     * @brief Define o periodo maximo entre passos para o StallGuard valer.
     *
     * Precisa ficar acima do TSTEP observado na velocidade de referenciamento.
     * Zero desativa o recurso.
     *
     * @param valor Periodo limite, de 0 a 1048575.
     */
    void set_tcoolthrs(uint32_t valor);

    uint32_t tcoolthrs(void) const { return tcoolthrs_; }

    /**
     * @brief Le o periodo entre passos medido pelo proprio chip.
     *
     * E o numero a observar para escolher TCOOLTHRS: rode na velocidade de
     * referenciamento, veja o valor, e adote algo acima dele.
     *
     * @return Periodo em ciclos de clock interno. Alto com o motor parado.
     */
    uint32_t tstep(void);

    /**
     * @brief Le o fator de escala que o StealthChop ajusta sozinho.
     *
     * O StealthChop mede a resistencia da bobina nos primeiros ciclos de
     * movimento e vai corrigindo o acionamento. Enquanto esse numero muda, a
     * autoescala ainda esta trabalhando — e enquanto ela trabalha, o SG_RESULT
     * sobe de baixo para cima sem relacao com a carga.
     *
     * E o criterio para saber quando a leitura de carga passa a significar
     * algo. Medido nesta bancada: parte de 7, sobe para 13 e assenta em 16,
     * levando perto de dois segundos.
     *
     * @return De 0 a 255. Zero quando o quadro se perde.
     */
    uint8_t pwm_escala(void);

    /// @return Nivel atual do pino de diagnostico, onde o disparo aparece.
    ///
    /// O nivel do instante nao e criterio suficiente: o sinal oscila mesmo com
    /// o travamento firme — medido em 87,6 % do tempo alto, numa condicao de
    /// travamento permanente. Quem precisa decidir deve acumular leituras em
    /// vez de confiar numa.
    bool diag(void) const { return io_ler(pin_diag_); }

    /**
     * @brief Le as falhas do driver numa unica consulta conferida.
     *
     * Bobina aberta nao e lida. Ver a implementacao.
     *
     * @param sobretemperatura Recebe o aviso de temperatura elevada.
     * @param curto            Recebe a indicacao de curto nas saidas.
     */
    void ler_falhas(bool &sobretemperatura, bool &curto);

  private:
    const uint8_t   pin_rx_;
    const uint8_t   pin_tx_;
    const uint8_t   pin_diag_;

    Tmc2209Uart     tmc_;

    bool     presente_    = false;
    uint8_t  versao_      = 0;
    uint16_t ultimo_sg_   = 0;
    uint32_t ultimo_tstep_ = 0;
    uint8_t  ultima_pwm_   = 0;
    uint32_t erros_leitura_ = 0;
    uint16_t corrente_ma_     = CORRENTE_PADRAO_MA;
    uint16_t corrente_ref_ma_ = CORRENTE_REFERENCIA_MA;
    /// Limiar de disparo, medido nesta bancada em 26/11/2026.
    ///
    /// Com 300 mA, 600 passos/s e 1/16 de microstep, a carga de repouso ficou
    /// em 80, oscilando de 72 a 88. O disparo acontece no DOBRO deste valor,
    /// entao 25 poe o ponto em 50 — abaixo da oscilacao normal com folga de 22,
    /// e alto o bastante para pegar o travamento, que derrubou a carga a 48.
    ///
    /// O valor anterior era 60, que punha o disparo em 120, ACIMA da carga de
    /// repouso. Com ele o chip via o eixo como travado desde o primeiro
    /// instante, e o referenciamento parava sozinho sem ter encostado em nada.
    uint8_t  sgthrs_      = 25;
    uint32_t tcoolthrs_   = 0;

    /// Divisao lida de volta do chip. Zero enquanto nada foi confirmado.
    uint16_t microstep_    = 0;
    bool     microstep_ok_ = false;

    /// Quantas vezes a configuracao precisou ser reescrita ate confirmar.
    uint8_t  tentativas_config_ = 0;

    static constexpr uint8_t TENTATIVAS_CONFIG = 5;
};
