// ML-KEM 交叉验算的小工具:吃一个封装公钥(ek),吐出 Go 标准库算出的
// 密文(ct)与共享密钥(ss)。
//
// 【为什么要它】FIPS 203 的解封装在密文非法时不会报错,而是按规范做「隐式拒绝」:
// 返回一个由密文哈希算出的伪随机密钥。于是两边的实现只要有一位不一致,症状就只有
// 「TLS 记录解不开」,看不到任何异常。用同一个 ek 让两套实现各算一遍再对比,
// 才能把「实现不一致」和「密钥派生写错」分开。
//
// 用法:mlkem-check.exe <ek-hex>
package main

import (
	"crypto/mlkem"
	"encoding/hex"
	"fmt"
	"os"
)

func main() {
	if len(os.Args) < 2 {
		fmt.Fprintln(os.Stderr, "用法: mlkem-check <ek-hex>")
		os.Exit(2)
	}

	ek, err := hex.DecodeString(os.Args[1])
	if err != nil {
		fmt.Fprintln(os.Stderr, "ek 不是合法的十六进制:", err)
		os.Exit(2)
	}

	key, err := mlkem.NewEncapsulationKey768(ek)
	if err != nil {
		fmt.Fprintln(os.Stderr, "Go 不认这个封装公钥:", err)
		os.Exit(1)
	}

	// Go 的 Encapsulate 返回 (共享密钥, 密文) —— 顺序和别的实现相反,别想当然。
	sharedKey, ciphertext := key.Encapsulate()
	fmt.Println(hex.EncodeToString(ciphertext))
	fmt.Println(hex.EncodeToString(sharedKey))
}
