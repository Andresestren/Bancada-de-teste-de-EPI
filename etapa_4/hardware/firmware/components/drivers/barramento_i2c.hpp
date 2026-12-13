#pragma once

/**
 * @file barramento_i2c.hpp
 * @brief O barramento I2C da placa, sobre o driver i2c_master do ESP-IDF.
 *
 * Um barramento so (GPIO47/48, 400 kHz) atende os dois
 * INA226, o BME280 e, mais adiante, o display OLED.
 *
 * O driver do ESP-IDF serializa as transacoes por conta propria, mas a regra
 * do firmware continua valendo: quem fala no barramento durante a operacao e
 * a tarefa Sensores.
 */

#include <cstdint>

#include "driver/i2c_master.h"

namespace barramento_i2c
{
  /// Prazo de cada transacao.
  constexpr int PRAZO_MS = 50;

  /// Cria o barramento. Chamar uma vez, antes de qualquer dispositivo.
  bool iniciar(uint8_t pino_sda, uint8_t pino_scl, uint32_t frequencia_hz);

  /// Verifica se ha alguem respondendo no endereco (ACK).
  bool responde(uint8_t endereco);

  /// Registra um dispositivo no barramento. Devolve nullptr se o barramento
  /// nao foi iniciado. Nao exige que o dispositivo responda agora.
  i2c_master_dev_handle_t dispositivo(uint8_t endereco);
}
