#pragma once

/**
 * @file io.hpp
 * @brief Pinos digitais, sobre o driver de GPIO do ESP-IDF.
 *
 * Funcoes curtas para configurar, escrever e ler pinos. Escrita e leitura sao
 * gpio_set_level() e gpio_get_level(), rapidas o bastante para os pulsos
 * feitos a mao (o SCLK do ADS1232).
 */

#include <cstdint>

#include "driver/gpio.h"

/// Saida digital. O pino tambem pode ser lido de volta.
static inline void io_config_saida(uint8_t pino)
{
  gpio_config_t cfg = {};
  cfg.pin_bit_mask  = 1ULL << pino;
  cfg.mode          = GPIO_MODE_INPUT_OUTPUT;
  cfg.pull_up_en    = GPIO_PULLUP_DISABLE;
  cfg.pull_down_en  = GPIO_PULLDOWN_DISABLE;
  cfg.intr_type     = GPIO_INTR_DISABLE;
  gpio_config(&cfg);
}

/// Entrada digital sem pull interno: os pull-ups desta placa sao externos.
static inline void io_config_entrada(uint8_t pino)
{
  gpio_config_t cfg = {};
  cfg.pin_bit_mask  = 1ULL << pino;
  cfg.mode          = GPIO_MODE_INPUT;
  cfg.pull_up_en    = GPIO_PULLUP_DISABLE;
  cfg.pull_down_en  = GPIO_PULLDOWN_DISABLE;
  cfg.intr_type     = GPIO_INTR_DISABLE;
  gpio_config(&cfg);
}

static inline void io_escrever(uint8_t pino, bool alto)
{
  gpio_set_level((gpio_num_t)pino, alto ? 1 : 0);
}

static inline bool io_ler(uint8_t pino)
{
  return gpio_get_level((gpio_num_t)pino) != 0;
}
