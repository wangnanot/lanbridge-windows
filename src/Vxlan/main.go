// lanbridge-vxlan: TAP <-> VXLAN/UDP bridge on Windows.
//
// 在 Windows 上把 LANBRIDGE 的 L2 能力跟 Linux 客户端对齐:
//   [TAP-Windows 适配器] <-> [本程序] <-> [UDP socket on WG inner IP] <-> [WG tunnel] <-> Hub
//
// 怎么连起来:
//   1. WireGuard for Windows 已经把 WG 隧道拉起 (wintun adapter, 给了我们 WG 内部 IP)
//   2. 本程序绑 UDP 4789 到那个 WG 内部 IP (--local)
//   3. 本程序打开 TAP-Windows 适配器 (默认第一个, --tap 覆盖)
//   4. TAP -> 帧 -> 加 8 字节 VXLAN 头 -> UDP 送 Hub (--remote, 默认 100.64.0.1)
//   5. UDP <- VXLAN 包 <- 剥 VXLAN 头 -> 写 TAP -> Windows 协议栈
//
// 想做实际 L2 (ARP/广播/PROFINET DCP/PLC 刷机), 别忘了:
//   - 给 TAP 适配器配上一个跟现场 LAN 同段的 IP (PowerShell 弄)
//   - TAP MTU = 1370 (1420 WG MTU - 50 VXLAN 外层封装)
//
// 用法:
//   lanbridge-vxlan.exe --vni 1 --local 100.64.1.3 --remote 100.64.0.1

package main

import (
	"context"
	"encoding/binary"
	"flag"
	"fmt"
	"log"
	"net"
	"os"
	"os/signal"
	"sync"
	"sync/atomic"
	"syscall"
	"time"

	"github.com/songgao/water"
)

const (
	defaultPort = 4789
	vxlanHdrLen = 8
	maxFrame    = 65536
)

var (
	flagTAP    = flag.String("tap", "", "TAP-Windows adapter name (auto-detect first TAP-Windows V9 if empty)")
	flagVNI    = flag.Int("vni", 1, "VXLAN VNI (= site_id 在 Hub sites.yaml 里)")
	flagLocal  = flag.String("local", "", "Local UDP bind IP (= 操作员 WG 内 IP)")
	flagRemote = flag.String("remote", "100.64.0.1", "Remote VTEP IP (Hub 内部 IP, 全 site 共用)")
	flagPort   = flag.Int("port", defaultPort, "VXLAN UDP port")
	flagDebug  = flag.Bool("debug", false, "more verbose logging")
	flagTrace  = flag.Bool("trace", false, "per-packet logging (very noisy; stays off even with --debug — guards against disk-fill)")
	flagStats  = flag.Bool("stats", true, "周期性打印转发计数")
)

type Counters struct {
	tapToUDP atomic.Uint64
	udpToTAP atomic.Uint64
	tapBytes atomic.Uint64
	udpBytes atomic.Uint64
}

func main() {
	flag.Parse()

	log.SetFlags(log.LstdFlags | log.Lmicroseconds)
	log.SetPrefix("[lanbridge-vxlan] ")

	if *flagLocal == "" {
		log.Fatal("--local 必填 (操作员 WG 内 IP, 来自 .conf [Interface].Address)")
	}
	if *flagVNI < 1 || *flagVNI > 0xFFFFFF {
		log.Fatalf("--vni 范围 1-16777215, 给了 %d", *flagVNI)
	}

	localIP := net.ParseIP(*flagLocal)
	if localIP == nil || localIP.To4() == nil {
		log.Fatalf("--local 不是有效 IPv4: %s", *flagLocal)
	}
	remoteIP := net.ParseIP(*flagRemote)
	if remoteIP == nil || remoteIP.To4() == nil {
		log.Fatalf("--remote 不是有效 IPv4: %s", *flagRemote)
	}

	// ── 打开 TAP-Windows ────────────────────────────────────
	tapConf := water.Config{DeviceType: water.TAP}
	tapConf.PlatformSpecificParams = water.PlatformSpecificParams{
		ComponentID:   "tap0901",
		InterfaceName: *flagTAP,
	}
	tap, err := water.New(tapConf)
	if err != nil {
		log.Fatalf("打开 TAP 失败: %v\n"+
			"  - Get-NetAdapter 看一下有没有 'TAP-Windows Adapter V9'\n"+
			"  - 没装的话拿 OpenVPN 的 tap-windows 9.x.x 驱动\n",
			err)
	}
	defer tap.Close()
	log.Printf("TAP 已打开: %s", tap.Name())

	// ── UDP socket ─────────────────────────────────────────
	laddr := &net.UDPAddr{IP: localIP, Port: *flagPort}
	raddr := &net.UDPAddr{IP: remoteIP, Port: *flagPort}

	udp, err := net.ListenUDP("udp4", laddr)
	if err != nil {
		log.Fatalf("UDP 绑定 %s 失败: %v\n"+
			"  - WG 隧道起来了吗? (wg show) — 没起来这个 IP 不存在\n",
			laddr, err)
	}
	defer udp.Close()
	log.Printf("UDP 监听 %s, 远端 VTEP %s", laddr, raddr)

	// ── 预构建 VXLAN 头模板 ─────────────────────────────────
	var vxlanHdr [vxlanHdrLen]byte
	vxlanHdr[0] = 0x08 // I bit (VNI valid)
	// VNI 24-bit big-endian, 放 bytes[4..6], byte[7] = 0
	binary.BigEndian.PutUint32(vxlanHdr[4:8], uint32(*flagVNI)<<8)

	cnt := &Counters{}

	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()

	var wg sync.WaitGroup
	wg.Add(2)

	// ── TAP -> UDP (encap) ─────────────────────────────────
	go func() {
		defer wg.Done()
		buf := make([]byte, maxFrame)
		// out 必须能容纳 8 字节 VXLAN 头 + 最大一帧, 否则大帧会切片越界 panic
		out := make([]byte, vxlanHdrLen+maxFrame)
		copy(out[:vxlanHdrLen], vxlanHdr[:])
		for ctx.Err() == nil {
			n, err := tap.Read(buf)
			if err != nil {
				if ctx.Err() != nil {
					return
				}
				log.Printf("TAP 读错: %v", err)
				time.Sleep(50 * time.Millisecond)
				continue
			}
			if n < 14 { // 太短, 不是合法 ETH
				continue
			}
			if n > maxFrame { // 防御: 驱动异常/巨型帧, 避免越界
				continue
			}
			copy(out[vxlanHdrLen:], buf[:n])
			_, err = udp.WriteToUDP(out[:vxlanHdrLen+n], raddr)
			if err != nil {
				if ctx.Err() != nil {
					return
				}
				log.Printf("UDP 写错: %v", err)
				time.Sleep(50 * time.Millisecond) // 退避,避免瞬时错误下忙循环刷爆日志
				continue
			}
			cnt.tapToUDP.Add(1)
			cnt.tapBytes.Add(uint64(n))
			if *flagTrace {
				log.Printf("TAP->UDP %d bytes %s", n, ethSummary(buf[:n]))
			}
		}
	}()

	// ── UDP -> TAP (decap) ─────────────────────────────────
	go func() {
		defer wg.Done()
		buf := make([]byte, maxFrame)
		for ctx.Err() == nil {
			n, src, err := udp.ReadFromUDP(buf)
			if err != nil {
				if ctx.Err() != nil {
					return
				}
				log.Printf("UDP 读错: %v", err)
				time.Sleep(50 * time.Millisecond)
				continue
			}
			// 只接受来自 Hub VTEP 的封包。WG 内网里任何 peer 都能往
			// 本机 4789 发 VXLAN 包, 不校验来源会让别的 site 往本现场 LAN 注帧。
			if src == nil || !src.IP.Equal(remoteIP) {
				if *flagDebug {
					log.Printf("丢弃: 非法来源 %v (期望 %v)", src, remoteIP)
				}
				continue
			}
			if n < vxlanHdrLen+14 {
				continue
			}
			if buf[0]&0x08 == 0 {
				if *flagDebug {
					log.Printf("丢弃: VXLAN I 位未设")
				}
				continue
			}
			vni := uint32(buf[4])<<16 | uint32(buf[5])<<8 | uint32(buf[6])
			if int(vni) != *flagVNI {
				if *flagDebug {
					log.Printf("丢弃: VNI 不匹配 got=%d want=%d", vni, *flagVNI)
				}
				continue
			}
			payload := buf[vxlanHdrLen:n]
			_, err = tap.Write(payload)
			if err != nil {
				if ctx.Err() != nil {
					return
				}
				log.Printf("TAP 写错: %v", err)
				continue
			}
			cnt.udpToTAP.Add(1)
			cnt.udpBytes.Add(uint64(len(payload)))
			if *flagTrace {
				log.Printf("UDP->TAP %d bytes %s", len(payload), ethSummary(payload))
			}
		}
	}()

	// ── stats printer ──────────────────────────────────────
	if *flagStats {
		go func() {
			t := time.NewTicker(30 * time.Second)
			defer t.Stop()
			var lastT, lastU uint64
			for {
				select {
				case <-ctx.Done():
					return
				case <-t.C:
					tx := cnt.tapToUDP.Load()
					rx := cnt.udpToTAP.Load()
					log.Printf("stats: TAP->UDP %d pkts (Δ%d) %d B; UDP->TAP %d pkts (Δ%d) %d B",
						tx, tx-lastT, cnt.tapBytes.Load(),
						rx, rx-lastU, cnt.udpBytes.Load())
					lastT, lastU = tx, rx
				}
			}
		}()
	}

	sigs := make(chan os.Signal, 1)
	signal.Notify(sigs, syscall.SIGINT, syscall.SIGTERM)
	log.Printf("running, ctrl+c to stop")
	<-sigs
	log.Printf("收到信号, 关闭")
	cancel()
	tap.Close()
	udp.Close()
	wg.Wait()
}

func ethSummary(frame []byte) string {
	if len(frame) < 14 {
		return "(short)"
	}
	dst := frame[0:6]
	src := frame[6:12]
	et := binary.BigEndian.Uint16(frame[12:14])
	desc := ""
	switch et {
	case 0x0806:
		desc = "ARP"
	case 0x0800:
		desc = "IPv4"
	case 0x86DD:
		desc = "IPv6"
	default:
		desc = fmt.Sprintf("0x%04x", et)
	}
	return fmt.Sprintf("dst=%s src=%s type=%s", macStr(dst), macStr(src), desc)
}

func macStr(b []byte) string {
	return fmt.Sprintf("%02x:%02x:%02x:%02x:%02x:%02x", b[0], b[1], b[2], b[3], b[4], b[5])
}
