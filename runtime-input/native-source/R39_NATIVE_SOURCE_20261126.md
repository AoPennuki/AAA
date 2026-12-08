# R39 原生 WebRTC 组件构建源码

此归档来自原生候选所用的本机源码目录。版本为 libdatachannel 0.24.8、libjuice `4fa015bb029c254443e01f1ead24360df40ceb2e`、usrsctp `6a768c4618ca2442cfda21064075f84ff94c1863`、plog `94899e0b926ac1b0f4750bfbd495167b4a6ae9ef` 和 Mbed TLS 3.6.6。Mbed TLS 的配置在 `include/mbedtls/mbedtls_config.h` 中启用 `MBEDTLS_SSL_DTLS_SRTP`。

原始构建使用 Visual Studio 2022 Build Tools 和 x64。以下命令按记录的配置在解压后的空构建目录中配置并编译。

```powershell
$prefix = Join-Path $PWD 'mbedtls-prefix'
cmake -S mbedtls-3.6.6 -B mbedtls-build -G 'Visual Studio 17 2022' -A x64 -DENABLE_PROGRAMS=OFF -DENABLE_TESTING=OFF -DUSE_STATIC_MBEDTLS_LIBRARY=ON -DUSE_SHARED_MBEDTLS_LIBRARY=OFF
cmake --build mbedtls-build --config Release
cmake --install mbedtls-build --config Release --prefix $prefix
cmake -S libdatachannel-0.24.8 -B datachannel-build -G 'Visual Studio 17 2022' -A x64 "-DCMAKE_PREFIX_PATH:PATH=$prefix" -DBUILD_SHARED_LIBS=ON -DUSE_MBEDTLS=ON -DNO_MEDIA=ON -DNO_WEBSOCKET=ON -DNO_EXAMPLES=ON -DNO_TESTS=ON
cmake --build datachannel-build --config Release
```

产物位于 `datachannel-build/Release/datachannel.dll`。插件 QA 产物实际使用的原生 DLL SHA-256 为 `03D3BE12DC135B040AC158629E91E012A5D6371229A5F72751961450F4D78079`。使用归档源码在独立目录重新构建成功，产物 SHA-256 为 `30A3F418E6267B509C2B2A4E7EAEC0D3885EFCAAC0FEBF48569F85BD82D5ABC4`。该产物通过三组本机角色发布和回放用例。两份产物的校验值不同，发布测试包仍使用原始已验收 DLL。
