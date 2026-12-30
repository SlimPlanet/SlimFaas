/* Linux diagnostic based on the 2026-11-08 loopback probe. Store counts only.
   One outgoing copy per selected interface. No packet data is written. */
#define _GNU_SOURCE
#include <arpa/inet.h>
#include <errno.h>
#include <linux/if_packet.h>
#include <linux/if_ether.h>
#include <net/if.h>
#include <poll.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>

static volatile sig_atomic_t stopped;
static void finish(int sig) { (void)sig; stopped = 1; }

static long tick(void) {
    struct timespec ts;
    clock_gettime(CLOCK_REALTIME, &ts);
    return ts.tv_sec * 10 + ts.tv_nsec / 100000000;
}

static unsigned port(const unsigned char *p) { return p[0] * 256u + p[1]; }
static int private_port(unsigned p) { return (p >= 3162 && p <= 3164) || p == 3262; }
static int application(unsigned p) {
    return (p >= 31020 && p <= 31023) || p == 31080 || p == 5000 || p == 39777;
}

struct flow {
    uint32_t src, dst;
    unsigned sport, dport;
    unsigned long packets, ipv4, payload, frames, syn, fin, reset;
};
static struct flow table[4096];
static size_t used;

static int record(const unsigned char *frame, size_t length) {
    if (length < 34 || port(frame + 12) != ETH_P_IP) return 0;
    const unsigned char *ip = frame + 14;
    if (ip[9] != 6) return 0;
    unsigned ihl = (ip[0] & 15) * 4, total = port(ip + 2);
    if ((ip[0] >> 4) != 4 || ihl < 20 || (port(ip + 6) & 0x3fff) ||
        length < 14 + ihl + 20 || total < ihl + 20 || length < 14 + total) return -1;
    const unsigned char *tcp = ip + ihl;
    unsigned a = port(tcp), b = port(tcp + 2), header = (tcp[12] >> 4) * 4;
    if (header < 20 || total < ihl + header) return -1;
    if (!private_port(a) && !private_port(b) && !application(a) && !application(b)) return 0;
    /* Collapse ephemeral ports on application traffic only. */
    if (!private_port(a) && !private_port(b)) {
        if (!application(a)) a = 0;
        if (!application(b)) b = 0;
    }
    uint32_t src, dst;
    memcpy(&src, ip + 12, 4);
    memcpy(&dst, ip + 16, 4);
    size_t i;
    for (i = 0; i < used; ++i)
        if (table[i].src == src && table[i].dst == dst && table[i].sport == a && table[i].dport == b) break;
    if (i == used) {
        if (used == sizeof(table)/sizeof(table[0])) return -1;
        table[used++] = (struct flow){ .src = src, .dst = dst, .sport = a, .dport = b };
    }
    struct flow *f = &table[i];
    ++f->packets;
    f->ipv4 += total;
    f->payload += total - ihl - header;
    f->frames += length;
    f->syn += !!(tcp[13] & 2);
    f->fin += !!(tcp[13] & 1);
    f->reset += !!(tcp[13] & 4);
    return 0;
}

static void flush(long bin) {
    for (size_t i = 0; i < used; ++i) {
        const struct flow *f = &table[i];
        char src[INET_ADDRSTRLEN], dst[INET_ADDRSTRLEN];
        inet_ntop(AF_INET, &f->src, src, sizeof(src));
        inet_ntop(AF_INET, &f->dst, dst, sizeof(dst));
        printf("%ld,%s,%u,%s,%u,%lu,%lu,%lu,%lu,%lu,%lu,%lu\n", bin, src, f->sport,
               dst, f->dport, f->packets, f->ipv4, f->payload, f->frames, f->syn, f->fin, f->reset);
    }
    used = 0;
    fflush(stdout);
}

int main(int argc, char **argv) {
    if (argc != 2) return 2;
    unsigned index = if_nametoindex(argv[1]);
    if (!index) return 2;
    int fd = socket(AF_PACKET, SOCK_RAW, 0);
    if (fd < 0) { perror("socket"); return 2; }
    int size = 8 * 1024 * 1024;
    setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &size, sizeof(size));
    struct sockaddr_ll address = { .sll_family = AF_PACKET, .sll_protocol = htons(ETH_P_ALL),
                                   .sll_ifindex = (int)index };
    if (bind(fd, (struct sockaddr *)&address, sizeof(address))) { perror("bind"); return 2; }
    signal(SIGTERM, finish);
    signal(SIGINT, finish);
    puts("tick,src,sport,dst,dport,packets,ipv4,payload,frames,syn,fin,reset");
    fflush(stdout);
    long bin = tick(), first = bin;
    unsigned long seen = 0, invalid = 0;
    struct pollfd poller = { .fd = fd, .events = POLLIN };
    while (!stopped) {
        int ok = poll(&poller, 1, 100);
        if (ok < 0 && errno == EINTR) continue;
        if (ok < 0) { perror("poll"); return 2; }
        long now = tick();
        if (now != bin) { flush(bin); bin = now; }
        if (!ok) continue;
        /* 14 + largest IPv4 header + minimum TCP header. MSG_TRUNC returns the full length. */
        unsigned char frame[94];
        socklen_t len = sizeof(address);
        ssize_t n = recvfrom(fd, frame, sizeof(frame), MSG_TRUNC, (struct sockaddr *)&address, &len);
        if (n < 0 && errno == EINTR) continue;
        if (n < 0) { perror("receive"); return 2; }
        ++seen;
        if (address.sll_pkttype == PACKET_OUTGOING && record(frame, (size_t)n)) ++invalid;
    }
    flush(bin);
    struct tpacket_stats stats;
    socklen_t len = sizeof(stats);
    if (getsockopt(fd, SOL_PACKET, PACKET_STATISTICS, &stats, &len)) return 2;
    close(fd);
    fprintf(stderr, "{\"first\":%ld,\"last\":%ld,\"received\":%lu,\"invalid\":%lu,"
                    "\"kernel_packets\":%u,\"kernel_drops\":%u}\n",
            first, bin, seen, invalid, stats.tp_packets, stats.tp_drops);
    return invalid || stats.tp_drops || ferror(stdout);
}
