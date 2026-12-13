# Drivers da placa: as classes da bancada (medidor de forca, eixo, rotinas,
# TMC2209, ADS1232, INA226) e a camada de acesso ao hardware sobre o ESP-IDF.
idf_component_register(
    SRCS
        # Classes da bancada
        "ads1232.cpp"
        "medidor_forca.cpp"
        "eixo.cpp"
        "ina226.cpp"
        "rotinas.cpp"
        "tmc_driver.cpp"
        # Acesso ao hardware sobre o ESP-IDF
        "ambiente_bme280.cpp"
        "barramento_i2c.cpp"
        "led_ws2812.cpp"
        "memoria_nvs.cpp"
        "porta_usb.cpp"
        "tmc2209_uart.cpp"
    INCLUDE_DIRS "."
    REQUIRES
        bme280
        esp_driver_gpio
        esp_driver_gptimer
        esp_driver_i2c
        esp_driver_rmt
        esp_driver_uart
        esp_driver_usb_serial_jtag
        esp_timer
        freertos
        nvs_flash
        soc
    PRIV_REQUIRES
        vfs)
