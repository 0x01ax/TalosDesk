// 验收用的 salamander 参照中继:本机 UDP 收包 → 按 hysteria 参考实现解混淆 →
// 转给真实的 Hysteria2 服务端(明文 QUIC)→ 回来的包再混淆回去。
//
// 【它解决什么问题】订阅里的 Hysteria2 节点多数不开混淆,手上未必有一台开着
// salamander 的服务端。这里把「服务端那一侧的混淆」单独做出来放在本机:
// 一侧是 TalosDesk 自己的 Salamander,另一侧是 apernet/hysteria 的算法,
// 两边只要有一位不一样,QUIC 握手就过不去 —— 不会出现「看着成功了,其实没走混淆」。
//
// 混淆规则(extras/obfs/salamander.go):
//
//	salt  = 8 字节随机,放在报文最前面
//	key   = BLAKE2b-256(PSK ‖ salt)
//	cipher= plain[i] ^ key[i % 32]
//
// 用法:
//
//	go run . -upstream server.example:443 -psk obfs-password
package main

import (
	"crypto/rand"
	"flag"
	"log"
	"net"
	"sync"

	"golang.org/x/crypto/blake2b"
)

const (
	saltLen = 8
	keyLen  = blake2b.Size256
)

func keyOf(psk, salt []byte) [keyLen]byte {
	input := make([]byte, 0, len(psk)+saltLen)
	input = append(input, psk...)
	input = append(input, salt...)
	return blake2b.Sum256(input)
}

func obfuscate(psk, in []byte) []byte {
	out := make([]byte, saltLen+len(in))
	if _, err := rand.Read(out[:saltLen]); err != nil {
		panic(err)
	}
	key := keyOf(psk, out[:saltLen])
	for i, c := range in {
		out[saltLen+i] = c ^ key[i%keyLen]
	}
	return out
}

func deobfuscate(psk, in []byte) ([]byte, bool) {
	if len(in) <= saltLen {
		return nil, false
	}
	key := keyOf(psk, in[:saltLen])
	out := make([]byte, len(in)-saltLen)
	for i, c := range in[saltLen:] {
		out[i] = c ^ key[i%keyLen]
	}
	return out, true
}

func main() {
	listen := flag.String("listen", "127.0.0.1:18443", "本机 UDP 监听(客户端连这里)")
	upstream := flag.String("upstream", "", "真实 Hysteria2 服务端 host:port")
	password := flag.String("psk", "", "obfs-password")
	flag.Parse()

	if *upstream == "" || *password == "" {
		log.Fatal("需要 -upstream 与 -psk")
	}

	psk := []byte(*password)

	ln, err := net.ListenPacket("udp", *listen)
	if err != nil {
		log.Fatal(err)
	}
	up, err := net.Dial("udp", *upstream)
	if err != nil {
		log.Fatal(err)
	}

	var clientMu sync.Mutex
	var client net.Addr // 只服务本机的一条连接,够验收用

	go func() {
		buf := make([]byte, 65536)
		for {
			n, err := up.Read(buf)
			if err != nil {
				log.Printf("upstream 收包结束: %v", err)
				return
			}
			clientMu.Lock()
			addr := client
			clientMu.Unlock()
			if addr == nil {
				continue
			}
			if _, err := ln.WriteTo(obfuscate(psk, buf[:n]), addr); err != nil {
				log.Printf("回包失败: %v", err)
				return
			}
		}
	}()

	log.Printf("salamander 中继就绪 %s -> %s", *listen, *upstream)
	buf := make([]byte, 65536)
	for {
		n, addr, err := ln.ReadFrom(buf)
		if err != nil {
			log.Printf("监听结束: %v", err)
			return
		}
		clientMu.Lock()
		if client != addr {
			client = addr
			log.Printf("客户端 %v", addr)
		}
		clientMu.Unlock()
		plain, ok := deobfuscate(psk, buf[:n])
		if !ok {
			continue
		}
		if _, err := up.Write(plain); err != nil {
			log.Printf("上行失败: %v", err)
			return
		}
	}
}
