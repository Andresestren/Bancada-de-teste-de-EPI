#pragma once

// Barramento I2C compartilhado (INA226 x2, BME280, display OLED)
#define PIN_SDA         47
#define PIN_SCL         48

// ADS1232 - conversor da celula de carga
#define PIN_ADS_DOUT     9
#define PIN_ADS_SCLK    10
#define PIN_ADS_PWDN    11

// WS2812D - LED indicador
#define PIN_LED_DIN     17

// TMC2209 - driver do motor de passo
#define PIN_MOT_DIR     37
#define PIN_MOT_STEP    38
#define PIN_MOT_DIAG    39
#define PIN_MOT_EN      40

// UART do TMC2209 (fio unico)
#define PIN_UART_TX     43
#define PIN_UART_RX     44

// Botoes de acao (ativos em nivel baixo, debounce por hardware)
#define PIN_BTN_B1      41
#define PIN_BTN_B2      42
#define PIN_BTN_B3       2
#define PIN_BTN_B4       1

// Enderecos I2C
#define ADDR_INA226_24V  0x40
#define ADDR_INA226_5V   0x45
#define ADDR_BME280      0x76

// Resistores shunt dos INA226
#define SHUNT_24V        0.02f
#define SHUNT_5V         0.11f
