
/*
 * hello.c
 *
 * STM32F103C8T6
 * NuttX Half-Duplex Ground Station Relay Controller
 *
 * USART1: Command reception
 * USART2: Debug logs (NuttX console)
 *
 * Commands:
 *   0xA1 = TX MODE
 *   0xA2 = RX MODE
 */

#include <nuttx/config.h>

#include <stdio.h>
#include <stdint.h>
#include <unistd.h>
#include <fcntl.h>
#include <errno.h>
#include <termios.h>

#include <arch/board/board.h>

#define GS_USART1_DEVICE  "/dev/ttyS1"
#define GS_USART1_BAUD    B115200

#define CMD_GS_TX         0xA1
#define CMD_GS_RX         0xA2

/****************************************************************************
 * TX MODE
 ****************************************************************************/

static void gs_relay_tx(void)
{
    printf("\n[GS] TX command received\n");
    printf("[GS] Switching relay to TX mode (Active-LOW)...\n");

    board_relay_set_tx();

    printf("[GS] PA0 = LOW  (Common ON)\n");
    printf("[GS] PA1 = LOW  (TX ON)\n");
    printf("[GS] PA4 = HIGH (RX OFF)\n");
    printf("[GS] PA5 = HIGH (Spare OFF)\n");
    printf("[GS] PA7 = HIGH (SPDT TTL TX ON)\n");
    printf("[GS] Ground Station is now in TX mode\n");
}

/****************************************************************************
 * RX MODE
 ****************************************************************************/

static void gs_relay_rx(void)
{
    printf("\n[GS] Switching relay to RX mode (Active-LOW)...\n");

    board_relay_set_rx();

    printf("[GS] PA0 = LOW  (Common ON)\n");
    printf("[GS] PA1 = HIGH (TX OFF)\n");
    printf("[GS] PA4 = LOW  (RX ON)\n");
    printf("[GS] PA5 = HIGH (Spare OFF)\n");
    printf("[GS] PA7 = LOW  (SPDT TTL RX/OFF)\n");
    printf("[GS] Ground Station is now in RX mode\n");
}

/****************************************************************************
 * USART1 Initialization
 ****************************************************************************/

static int gs_uart_initialize(int fd)
{
    struct termios tio;

    printf("[GS] Configuring USART1...\n");

    if (tcgetattr(fd, &tio) < 0)
    {
        printf("[ERROR] tcgetattr failed: %d\n", errno);
        return -errno;
    }

    tio.c_iflag = 0;
    tio.c_oflag = 0;
    tio.c_lflag = 0;

    tio.c_cflag &= ~(CSIZE | PARENB | CSTOPB);
    tio.c_cflag |= (CS8 | CLOCAL | CREAD);

#ifdef CRTSCTS
    tio.c_cflag &= ~CRTSCTS;
#endif

    tio.c_cc[VMIN]  = 1;
    tio.c_cc[VTIME] = 0;

    if (cfsetispeed(&tio, GS_USART1_BAUD) < 0)
    {
        printf("[ERROR] cfsetispeed failed: %d\n", errno);
        return -errno;
    }

    if (cfsetospeed(&tio, GS_USART1_BAUD) < 0)
    {
        printf("[ERROR] cfsetospeed failed: %d\n", errno);
        return -errno;
    }

    if (tcsetattr(fd, TCSANOW, &tio) < 0)
    {
        printf("[ERROR] tcsetattr failed: %d\n", errno);
        return -errno;
    }

    printf("[GS] USART1 configured successfully\n");
    printf("[GS] Baudrate: 115200, 8N1\n");

    return 0;
}

/****************************************************************************
 * Main
 ****************************************************************************/

int hello_main(int argc, char *argv[])
{
    int fd;
    int ret;
    uint8_t command;

    printf("\n");
    printf("========================================\n");
    printf(" Ground Station Relay Controller\n");
    printf(" STM32F103C8T6 + NuttX\n");
    printf("========================================\n");

    printf("[GS] USART2: Debug console\n");
    printf("[GS] USART1: Command interface\n");

    /* STEP 1: Initialize RX mode */

    printf("[GS] Initializing relay outputs...\n");

    gs_relay_rx();

    /* STEP 2: Open USART1 */

    printf("[GS] Opening USART1: %s\n", GS_USART1_DEVICE);

    fd = open(GS_USART1_DEVICE, O_RDWR);

    if (fd < 0)
    {
        printf("[ERROR] Cannot open USART1: %d\n", errno);
        gs_relay_rx();
        return -errno;
    }

    printf("[GS] USART1 opened successfully\n");

    /* STEP 3: Configure USART1 */

    ret = gs_uart_initialize(fd);

    if (ret < 0)
    {
        printf("[ERROR] USART1 initialization failed: %d\n", ret);

        gs_relay_rx();
        close(fd);

        return ret;
    }

    /* STEP 4: Command listener */

    printf("\n========================================\n");
    printf("[GS] Command listener active\n");
    printf("[GS] 0xA1 = TX MODE\n");
    printf("[GS] 0xA2 = RX MODE\n");
    printf("[GS] Default mode = RX\n");
    printf("[GS] Waiting for commands...\n");
    printf("========================================\n");

    while (1)
    {
        ret = read(fd, &command, 1);

        if (ret == 1)
        {
            printf("[USART1 RX] Received: 0x%02X\n", command);

            switch (command)
            {
                case CMD_GS_TX:

                    printf("[GS] TX command detected\n");
                    gs_relay_tx();
                    break;

                case CMD_GS_RX:

                    printf("[GS] RX command detected\n");
                    gs_relay_rx();
                    break;

                default:

                    printf("[WARNING] Unknown command: 0x%02X\n",
                           command);
                    break;
            }
        }
        else if (ret < 0)
        {
            if (errno == EINTR)
            {
                continue;
            }

            printf("[ERROR] USART1 read failed: %d\n", errno);
            printf("[GS] Returning to safe RX mode\n");

            gs_relay_rx();

            usleep(100000);
        }
    }

    close(fd);

    return 0;
}