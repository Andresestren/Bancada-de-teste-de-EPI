#pragma once

/**
 * @file porta_usb.hpp
 * @brief A USB nativa do ESP32-S3 (controlador USB Serial/JTAG), sobre o
 *        driver usb_serial_jtag do ESP-IDF.
 *
 * O PC ve a placa como uma porta COM, criada pelo proprio chip.
 *
 * A escrita aqui e TUDO OU NADA: o driver do ESP-IDF so poe a linha no buffer
 * se ela couber inteira, ou desiste dela inteira quando o prazo acaba. Nao
 * existe meia linha. Linha perdida inteira e honesta; o PC segura o valor
 * anterior e a soma de verificacao continua la para o que vier errado.
 */

#include <cstddef>
#include <cstdint>
#include <string>

namespace porta_usb
{
  /// Instala o driver. Chamar uma vez, no app_main.
  bool iniciar(size_t buffer_saida, size_t buffer_entrada);

  /// Capacidade do buffer de saida que o driver alocou; zero se falhou.
  size_t buffer_saida(void);

  /**
   * @brief Escreve a linha inteira ou nada.
   *
   * Sem computador ligado na USB, devolve falso na hora, sem esperar. Com o
   * computador ligado mas sem ler, espera ate o prazo e desiste da linha
   * inteira.
   */
  bool escrever(const char *dados, size_t total, uint32_t prazo_ms);

  /**
   * @brief Monta uma linha recebida, sem bloquear.
   *
   * Junta o que chegou ate encontrar '\n'. Se o PC parar no meio de uma linha
   * por mais de 50 ms, entrega o que veio.
   *
   * @return verdadeiro quando ha linha em `linha` (sem o '\n').
   */
  bool ler_linha(std::string &linha);
}
