/* USER CODE BEGIN Header */
/**
  ******************************************************************************
  * @file    radio_board_if.c
  * @author  MCD Application Team
  * @brief   This file provides an interface layer between MW and Radio Board
  ******************************************************************************
  * @attention
  *
  * Copyright (c) 2021 STMicroelectronics.
  * All rights reserved.
  *
  * This software is licensed under terms that can be found in the LICENSE file
  * in the root directory of this software component.
  * If no LICENSE file comes with this software, it is provided AS-IS.
  *
  ******************************************************************************
  */
/* USER CODE END Header */

/* Includes ------------------------------------------------------------------*/
#include "radio_board_if.h"
#include "stm32wlxx_hal.h"

/* USER CODE BEGIN Includes */

/* USER CODE END Includes */

/* External variables ---------------------------------------------------------*/
/* USER CODE BEGIN EV */

/* USER CODE END EV */

/* Private typedef -----------------------------------------------------------*/
/* USER CODE BEGIN PTD */

/* USER CODE END PTD */

/* Private define ------------------------------------------------------------*/
/* USER CODE BEGIN PD */

/* USER CODE END PD */

/* Private macro -------------------------------------------------------------*/
/* USER CODE BEGIN PM */

/* USER CODE END PM */

/* Private variables ---------------------------------------------------------*/
/* USER CODE BEGIN PV */

/* USER CODE END PV */

/* Private function prototypes -----------------------------------------------*/
/* USER CODE BEGIN PFP */
/* Ensure PA1, PA8, PC3, PC4, PC5 clocks stay enabled and remain push-pull
 * outputs in case CPU1 (NuttX) reconfigures PA1 (button) or PA8 after boot. */
static void RBI_EnsureRfPinsOutput(void)
{
    uint32_t clk = RCC_AHB2ENR_GPIOAEN | RCC_AHB2ENR_GPIOCEN;
    RCC->AHB2ENR     |= clk;
    RCC->C2AHB2ENR   |= clk;
    RCC->AHB2SMENR   |= clk;
    RCC->C2AHB2SMENR |= clk;

    /* PA1 (LNA_EN) and PA8 (PA_EN): General-purpose output (01b), Push-Pull */
    GPIOA->MODER  = (GPIOA->MODER & ~((3UL << 2) | (3UL << 16)))
                  | ((1UL << 2) | (1UL << 16));
    GPIOA->OTYPER &= ~((1UL << 1) | (1UL << 8));

    /* PC3 (FE_CTRL3), PC4 (FE_CTRL1), PC5 (FE_CTRL2): Output (01b), Push-Pull */
    GPIOC->MODER  = (GPIOC->MODER & ~((3UL << 6) | (3UL << 8) | (3UL << 10)))
                  | ((1UL << 6) | (1UL << 8) | (1UL << 10));
    GPIOC->OTYPER &= ~((1UL << 3) | (1UL << 4) | (1UL << 5));
}
/* USER CODE END PFP */

/* Exported functions --------------------------------------------------------*/
int32_t RBI_Init(void)
{
    RBI_EnsureRfPinsOutput();

    /* Very high speed, no pull-up/pull-down on PA1, PA8, PC3, PC4, PC5 */
    GPIOA->OSPEEDR |= ((3UL << 2) | (3UL << 16));
    GPIOA->PUPDR   &= ~((3UL << 2) | (3UL << 16));
    GPIOC->OSPEEDR |= ((3UL << 6) | (3UL << 8) | (3UL << 10));
    GPIOC->PUPDR   &= ~((3UL << 6) | (3UL << 8) | (3UL << 10));

    /* Default: All OFF (PA8=0, PA1=0, PC3=0, PC4=0, PC5=0) */
    GPIOA->BSRR = ((uint32_t)(GPIO_PIN_8 | GPIO_PIN_1) << 16);
    GPIOC->BSRR = ((uint32_t)(GPIO_PIN_3 | GPIO_PIN_4 | GPIO_PIN_5) << 16);

    return 0;
}

int32_t RBI_DeInit(void)
{
    GPIOA->BSRR = ((uint32_t)(GPIO_PIN_8 | GPIO_PIN_1) << 16);
    GPIOC->BSRR = ((uint32_t)(GPIO_PIN_3 | GPIO_PIN_4 | GPIO_PIN_5) << 16);

    HAL_GPIO_DeInit(GPIOA, GPIO_PIN_8 | GPIO_PIN_1);
    HAL_GPIO_DeInit(GPIOC, GPIO_PIN_3 | GPIO_PIN_4 | GPIO_PIN_5);
    return 0;
}

int32_t RBI_ConfigRFSwitch(RBI_Switch_TypeDef Config)
{
    /* Ensure GPIOA and GPIOC clocks and output modes stay active in CPU2 domain */
    RBI_EnsureRfPinsOutput();

    switch (Config)
    {
    case RBI_SWITCH_RFO_HP:
        /* High Power TX (+22 dBm):
         * Custom board: PA8 = 1 (PA ON), PA1 = 0 (LNA OFF)
         * Nucleo-WL55JC2: PC3 = 1 (CTRL3), PC4 = 0 (CTRL1), PC5 = 1 (CTRL2) */
        GPIOA->BSRR = GPIO_PIN_8 | ((uint32_t)GPIO_PIN_1 << 16);
        GPIOC->BSRR = GPIO_PIN_3 | GPIO_PIN_5 | ((uint32_t)GPIO_PIN_4 << 16);
        break;

    case RBI_SWITCH_RFO_LP:
        /* Low Power TX (+14 dBm):
         * Custom board: PA8 = 1 (PA ON), PA1 = 0 (LNA OFF)
         * Nucleo-WL55JC2 (UM2592 Table 12): PC3 = 1 (CTRL3), PC4 = 1 (CTRL1), PC5 = 1 (CTRL2) */
        GPIOA->BSRR = GPIO_PIN_8 | ((uint32_t)GPIO_PIN_1 << 16);
        GPIOC->BSRR = GPIO_PIN_3 | GPIO_PIN_4 | GPIO_PIN_5;
        break;

    case RBI_SWITCH_RX:
        /* Ground Station RX:
         * Custom board: PA8 = 0 (PA OFF), PA1 = 1 (LNA ON)
         * Nucleo-WL55JC2: PC3 = 1 (CTRL3), PC4 = 1 (CTRL1), PC5 = 0 (CTRL2) */
        GPIOA->BSRR = GPIO_PIN_1 | ((uint32_t)GPIO_PIN_8 << 16);
        GPIOC->BSRR = GPIO_PIN_3 | GPIO_PIN_4 | ((uint32_t)GPIO_PIN_5 << 16);
        break;

    case RBI_SWITCH_OFF:
    default:
        GPIOA->BSRR = ((uint32_t)(GPIO_PIN_8 | GPIO_PIN_1) << 16);
        GPIOC->BSRR = ((uint32_t)(GPIO_PIN_3 | GPIO_PIN_4 | GPIO_PIN_5) << 16);
        break;
    }

    return 0;
}

int32_t RBI_GetTxConfig(void)
{
  /* USER CODE BEGIN RBI_GetTxConfig_1 */

  /* USER CODE END RBI_GetTxConfig_1 */
#if defined(USE_BSP_DRIVER)
  /* Important note: BSP code is board dependent
   * STM32WL_Nucleo code can be found
   *       either in STM32CubeWL package under Drivers/BSP/STM32WLxx_Nucleo/
   *       or at https://github.com/STMicroelectronics/STM32CubeWL/tree/main/Drivers/BSP/STM32WLxx_Nucleo/
   * 1/ For User boards, the BSP/STM32WLxx_Nucleo/ directory can be copied and replaced in the project. The copy must then be updated depending:
   *       on board RF switch configuration (pin control, number of port etc)
   *       on TCXO configuration
   *       on DC/DC configuration
   *       on maximum output power that the board can deliver*/
  return BSP_RADIO_GetTxConfig();
#else
  /* 2/ Support both RFO_HP (>15 dBm, up to +22 dBm) and RFO_LP (<=15 dBm) */
  int32_t retcode = RBI_CONF_RFO_LP_HP;
  /* USER CODE BEGIN RBI_GetTxConfig_2 */
  /* USER CODE END RBI_GetTxConfig_2 */
  return retcode;
#endif  /* USE_BSP_DRIVER */
}

int32_t RBI_IsTCXO(void)
{
  /* USER CODE BEGIN RBI_IsTCXO_1 */

  /* USER CODE END RBI_IsTCXO_1 */
#if defined(USE_BSP_DRIVER)
  /* Important note: BSP code is board dependent
   * STM32WL_Nucleo code can be found
   *       either in STM32CubeWL package under Drivers/BSP/STM32WLxx_Nucleo/
   *       or at https://github.com/STMicroelectronics/STM32CubeWL/tree/main/Drivers/BSP/STM32WLxx_Nucleo/
   * 1/ For User boards, the BSP/STM32WLxx_Nucleo/ directory can be copied and replaced in the project. The copy must then be updated depending:
   *       on board RF switch configuration (pin control, number of port etc)
   *       on TCXO configuration
   *       on DC/DC configuration
   *       on maximum output power that the board can deliver*/
  return BSP_RADIO_IsTCXO();
#else
  /* 2/ Or implement RBI_IsTCXO here */
  int32_t retcode = IS_TCXO_SUPPORTED;
  /* USER CODE BEGIN RBI_IsTCXO_2 */
#warning user to provide its board code or to call his board driver functions
  /* USER CODE END RBI_IsTCXO_2 */
  return retcode;
#endif  /* USE_BSP_DRIVER  */
}

int32_t RBI_IsDCDC(void)
{
  /* USER CODE BEGIN RBI_IsDCDC_1 */

  /* USER CODE END RBI_IsDCDC_1 */
#if defined(USE_BSP_DRIVER)
  /* Important note: BSP code is board dependent
   * STM32WL_Nucleo code can be found
   *       either in STM32CubeWL package under Drivers/BSP/STM32WLxx_Nucleo/
   *       or at https://github.com/STMicroelectronics/STM32CubeWL/tree/main/Drivers/BSP/STM32WLxx_Nucleo/
   * 1/ For User boards, the BSP/STM32WLxx_Nucleo/ directory can be copied and replaced in the project. The copy must then be updated depending:
   *       on board RF switch configuration (pin control, number of port etc)
   *       on TCXO configuration
   *       on DC/DC configuration
   *       on maximum output power that the board can deliver*/
  return BSP_RADIO_IsDCDC();
#else
  /* 2/ Or implement RBI_IsDCDC here */
  int32_t retcode = IS_DCDC_SUPPORTED;
  /* USER CODE BEGIN RBI_IsDCDC_2 */
#warning user to provide its board code or to call his board driver functions
  /* USER CODE END RBI_IsDCDC_2 */
  return retcode;
#endif  /* USE_BSP_DRIVER  */
}

int32_t RBI_GetRFOMaxPowerConfig(RBI_RFOMaxPowerConfig_TypeDef Config)
{
  /* USER CODE BEGIN RBI_GetRFOMaxPowerConfig_1 */

  /* USER CODE END RBI_GetRFOMaxPowerConfig_1 */
#if defined(USE_BSP_DRIVER)
  /* Important note: BSP code is board dependent
   * STM32WL_Nucleo code can be found
   *       either in STM32CubeWL package under Drivers/BSP/STM32WLxx_Nucleo/
   *       or at https://github.com/STMicroelectronics/STM32CubeWL/tree/main/Drivers/BSP/STM32WLxx_Nucleo/
   * 1/ For User boards, the BSP/STM32WLxx_Nucleo/ directory can be copied and replaced in the project. The copy must then be updated depending:
   *       on board RF switch configuration (pin control, number of port etc)
   *       on TCXO configuration
   *       on DC/DC configuration
   *       on maximum output power that the board can deliver*/
  return BSP_RADIO_GetRFOMaxPowerConfig((BSP_RADIO_RFOMaxPowerConfig_TypeDef) Config);
#else
  /* 2/ Or implement RBI_RBI_GetRFOMaxPowerConfig here */
  int32_t ret = 0;
  /* USER CODE BEGIN RBI_GetRFOMaxPowerConfig_2 */
#warning user to provide its board code or to call his board driver functions
  if (Config == RBI_RFO_LP_MAXPOWER)
  {
    ret = 15; /*dBm*/
  }
  else
  {
    ret = 22; /*dBm*/
  }
  /* USER CODE END RBI_GetRFOMaxPowerConfig_2 */
  return ret;
#endif  /* USE_BSP_DRIVER  */
}
/* USER CODE BEGIN EF */

/* USER CODE END EF */

/* Private Functions Definition -----------------------------------------------*/
/* USER CODE BEGIN PrFD */

/* USER CODE END PrFD */
