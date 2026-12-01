// TLS 1.3 "判官":一个只用标准库的 Go 服务端,专门用来回答一个问题 ——
// 「我们拼出来的 ClientHello,Go 的 crypto/tls 收不收?」
//
// 【为什么要它】REALITY 服务端是 Go 写的(源码直接从 crypto/tls 打补丁来的),
// 它对 ClientHello 的严格程度和 BoringSSL 不一样:同一份报文,Apple 的站点能正常回
// ServerHello,Go 却会回 illegal_parameter。本地起一个 Go 服务端就能把这件事复现出来,
// 不必每次拨真节点、也不必猜是哪一位惹的。
//
// 用法:go run main.go  然后让探针把 ClientHello 发到 127.0.0.1:18444
package main

import (
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"crypto/x509/pkix"
	"fmt"
	"math/big"
	"net"
	"os"
	"time"
)

func selfSigned() tls.Certificate {
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		panic(err)
	}

	template := &x509.Certificate{
		SerialNumber: big.NewInt(1),
		Subject:      pkix.Name{CommonName: "oracle"},
		NotBefore:    time.Now().Add(-time.Hour),
		NotAfter:     time.Now().Add(24 * time.Hour),
		DNSNames:     []string{"oracle.local"},
		KeyUsage:     x509.KeyUsageDigitalSignature | x509.KeyUsageCertSign,
		ExtKeyUsage:  []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth},
		IsCA:         true,
	}

	der, err := x509.CreateCertificate(rand.Reader, template, template, &key.PublicKey, key)
	if err != nil {
		panic(err)
	}

	return tls.Certificate{Certificate: [][]byte{der}, PrivateKey: key}
}

func main() {
	addr := "127.0.0.1:18444"
	if len(os.Args) > 1 {
		addr = os.Args[1]
	}

	config := &tls.Config{
		Certificates: []tls.Certificate{selfSigned()},
		MinVersion:   tls.VersionTLS13,
		NextProtos:   []string{"h2", "http/1.1"},
	}

	// 把服务端自己算出的握手交通密钥写出来:客户端那头拿同一个 ClientHello 算一遍,
	// 两边一比就知道差异是出在「共享密钥/转录哈希」还是「key/iv 展开」——
	// 不写这一手,解不开记录时只能靠猜。
	if log, err := os.OpenFile("oracle-keys.log", os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600); err == nil {
		defer log.Close()
		config.KeyLogWriter = log
	}

	listener, err := net.Listen("tcp", addr)
	if err != nil {
		fmt.Println("监听失败:", err)
		os.Exit(1)
	}

	fmt.Printf("Go TLS 1.3 判官已就绪 %s(等一份 ClientHello)\n", addr)

	for {
		conn, err := listener.Accept()
		if err != nil {
			fmt.Println("accept:", err)
			continue
		}

		go func(c net.Conn) {
			defer c.Close()
			_ = c.SetDeadline(time.Now().Add(15 * time.Second))

			tlsConn := tls.Server(c, config)
			// 握手在第一次读写时才真正发生,失败时 Go 会自己回一条 alert。
			if err := tlsConn.Handshake(); err != nil {
				fmt.Println("握手失败:", err)
				return
			}

			state := tlsConn.ConnectionState()
			fmt.Printf("握手成功:版本 %s 套件 %s 组 %s\n",
				tls.VersionName(state.Version), tls.CipherSuiteName(state.CipherSuite), state.CurveID)
		}(conn)
	}
}
