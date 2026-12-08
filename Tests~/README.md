# 测试

都需要一份 Unity 写出的服务配置：进一次 Play 后在 `<工程>/Temp/AirHotReload/<session>/config.json`。服务端先构建到任意目录：

```sh
dotnet build Server~ -c Release -o <build>
```

## 回归（补丁源码 golden 比对）

```sh
python -I Tests~/regress.py <build> <config.json>            # 比对，有差异退出码 1
python -I Tests~/regress.py <build> <config.json> --update   # 有意改变输出后更新 golden
```

- 本包用例（`TestTarget/`）的 golden 在 `golden/`，进仓库
- 工程用例写在 `cases.local.txt`（每行 `名字 once|bench 路径`），golden 在 `golden.local/`，都不进仓库；工程代码变了要先 `--update`
- `once`：对文件出一次补丁；`bench`：把 baseline 换成空文本，文件里全部成员按改动处理
- 比对前 metadata token 归一成 `0xTOKEN`，`#line` / `#pragma checksum` 里的绝对路径换成 `<pkg>/`、`<project>/`；摘要 `summary.txt` 去掉了耗时

## 常驻协议

```sh
python -I Tests~/resident_test.py <build>/AirHotReload.Server.dll <config.json> <临时目录>
```

模拟 Unity 走一遍启动、预热、sync、断线重连、begin、出补丁、改回原样、错误口令、exit，只改临时目录里的文件。末行 `RESULT PASS` / `FAIL`。
