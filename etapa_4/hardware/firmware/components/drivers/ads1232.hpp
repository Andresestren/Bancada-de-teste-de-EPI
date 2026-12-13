#pragma once

#include <cstdint>

#include "freertos/FreeRTOS.h"

/**
 * @brief Driver para o conversor ADS1232 da celula de carga.
 *
 * A comunicacao e feita por bit-bang em dois fios (SCLK e DRDY/DOUT). Nao existe
 * biblioteca canonica para este componente; o que circula publicamente sao
 * adaptacoes de codigo do HX711, que possui protocolo semelhante mas nao igual.
 *
 * Ganho (128), taxa de amostragem (10 SPS) e selecao de canal sao definidos por
 * pinos de hardware nesta placa, portanto nao ha configuracao por software.
 *
 * Restricao de temporizacao: o ADS1232 entra em modo de baixo consumo se SCLK
 * permanecer em nivel alto por tempo prolongado. Por isso a leitura dos 24 bits
 * ocorre dentro de uma secao critica, sem possibilidade de preempcao pelo
 * escalonador do FreeRTOS.
 *
 * Filtragem: um conversor de 24 bits operando com ganho 128 apresenta agitacao
 * permanente nos bits menos significativos, originada em ruido termico dos
 * componentes e em acoplamento da rede eletrica. Isso e comportamento esperado,
 * nao defeito. O driver aplica dois estagios em cascata:
 *
 *   1. Mediana de 5 amostras - remove picos isolados sem arrastar a media
 *   2. Media movel de 8 amostras - reduz o ruido aleatorio restante
 *
 * A mediana precede a media porque um unico pico de grande amplitude
 * contaminaria o resultado por todas as amostras seguintes da janela.
 */
class ADS1232
{
  public:
    /// Numero de amostras da media movel
    static constexpr uint8_t TAM_MEDIA = 8;

    /// Numero de amostras do filtro de mediana
    static constexpr uint8_t TAM_MEDIANA = 5;

    /**
     * @brief Construtor.
     *
     * @param pin_dout Pino de dados / data ready.
     * @param pin_sclk Pino de clock serial.
     * @param pin_pwdn Pino de power down.
     */
    ADS1232(uint8_t pin_dout, uint8_t pin_sclk, uint8_t pin_pwdn);

    /**
     * @brief Configura os pinos e liga o conversor.
     */
    void begin(void);

    /**
     * @brief Verifica se ha uma conversao pronta para leitura.
     *
     * @return Verdadeiro quando DRDY/DOUT esta em nivel baixo.
     */
    bool is_ready(void);

    /**
     * @brief Le uma conversao de 24 bits, sem filtragem nem tara.
     *
     * @return Valor com sinal da conversao.
     */
    int32_t read_raw(void);

    /**
     * @brief Esvazia as janelas dos filtros.
     *
     * Usado antes de uma tara ou calibracao, para que as amostras anteriores
     * nao sejam arrastadas para dentro da media.
     */
    void limpar_filtros(void);

    /**
     * @brief Aplica os filtros a um valor ja lido.
     *
     * E o caminho que o medidor de forca usa: ela examina a amostra bruta
     * antes de alimenta-la aos filtros, descartando as que nao correspondem a
     * medicao, e mantem o proprio zero, gravado em memoria nao volatil. A tara
     * mora la, e nao aqui.
     *
     * @param amostra Valor bruto.
     *
     * @return Valor filtrado.
     */
    int32_t filtrar_valor(int32_t amostra);

    /**
     * @brief Bloqueia ate haver uma conversao disponivel.
     *
     * @param timeout_ms Tempo maximo de espera.
     *
     * @return Falso se o prazo se esgotou sem conversao.
     */
    bool aguardar(uint32_t timeout_ms);

    /**
     * @brief Ultimo valor bruto lido, sem filtro nem tara.
     *
     * @return Ultima conversao bruta.
     */
    int32_t last_raw(void) const { return ultimo_bruto; }

    /**
     * @brief Numero de conversoes lidas desde a inicializacao.
     *
     * A 10 SPS o contador deve avancar cerca de dez unidades por segundo. Um
     * contador parado indica falha no sinal de data ready.
     *
     * @return Contagem acumulada.
     */
    uint32_t conversions(void) const { return contador; }

    /**
     * @brief Verifica se o conversor esta saturado.
     *
     * Com a celula desconectada, as entradas diferenciais ficam flutuando e o
     * amplificador satura contra um extremo da escala. O valor resultante e fixo
     * e nao corresponde a medicao alguma.
     *
     * @return Verdadeiro se a leitura esta proxima do limite da escala.
     */
    bool is_saturated(void) const;

    /**
     * @brief Retira o conversor do modo de baixo consumo.
     */
    void power_up(void);

  private:
    uint8_t pin_dout;
    uint8_t pin_sclk;
    uint8_t pin_pwdn;

    int32_t  ultimo_bruto;
    int32_t  ultimo_filtrado;
    uint32_t contador;

    int32_t buf_mediana[TAM_MEDIANA];
    uint8_t idx_mediana;

    int32_t buf_media[TAM_MEDIA];
    uint8_t idx_media;
    uint8_t preenchidas;

    portMUX_TYPE mux = portMUX_INITIALIZER_UNLOCKED;

    /**
     * @brief Aplica os dois estagios de filtragem a uma amostra nova.
     *
     * @param amostra Valor bruto recem-lido.
     *
     * @return Valor filtrado.
     */
    int32_t filtrar(int32_t amostra);

};
