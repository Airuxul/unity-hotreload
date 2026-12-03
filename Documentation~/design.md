# Air Hot Reload 设计

Play 模式下改 C# 代码不触发域重载，保存后直接替换正在运行的方法。

## 1. 总体结构

```
Unity Editor（进程内，薄）                    dotnet 服务进程（Server~，重）
 HotReloadService                             Program
  ├ 进 Play：写 config.json，启动/唤醒服务 ──→  ├ 读 config：程序集、源文件、宏、引用
  ├ 读服务 stdout（JSON 行）           ←──     ├ 快照 baseline 源码，FileSystemWatcher 监听
  ├ PatchApplier                               ├ PatchBuilder：Roslyn 语义分析 + 改写
  │   Assembly.Load → 关可见性检查 → detour     ├ 编译补丁 dll + pdb 到 Temp
  └ 扩展点回调（IHotReloadListener）           └ 输出 patch / error 消息
 Runtime（仅编辑器平台）：FieldStore、PatchOf/PatchMethod 特性、HR 辅助函数
```

- Roslyn 只在外部进程里，Unity 里不放任何 Roslyn dll。
- 只在 Play 期间生效。依赖 Preferences › Script Changes While Playing = Recompile After Finished Playing，退出 Play 后 Unity 正常全量编译，补丁全部作废。
- 通信：Unity → 服务走 stdin，服务 → Unity 走 stdout，每行一条 JSON。服务监视父进程 pid，Unity 退出或域重载后自动退出。

## 2. 补丁生成（服务端）

补丁的输入只有两样：**当前源码** 和 **baseline**（进 Play 时的源码快照，等于当前已加载 dll 的源码）。每个补丁都相对 baseline 累计生成，与前一个补丁无关。

1. 收集文件：改动的文件，加上文件里 partial 类型的其他部分（在同程序集 baseline 文本里查 `partial ... Name`）。
2. 语义编译 SM0：上面这些文件的当前版本 + 原程序集 dll + 原程序集全部引用。源码里的类型会覆盖 dll 里的同名类型（CS0436，忽略）。开 `MetadataImportOptions.All` 和内部开关 `IgnoreAccessibility`，私有成员可见。
3. 逐类型、逐成员对比 baseline（语法等价比较，忽略空白注释）：
   - 原 dll 里有、方法体变了 → **修改**，detour；
   - 原 dll 里没有 → **新增**；
   - 没变 → 不进补丁（减少改写失败面）。
4. 生成补丁类：保留原文件的 using 与 namespace 结构，把类型 `Foo` 换成 `abstract class Foo__HR{n} : <Foo 的基类>`（静态类保持静态）。补丁里不再声明 `Foo`，于是所有 `Foo` 引用自然落到原 dll 的 `Foo`。
5. 方法体改写规则（依据 SM0 的符号）：

| 原写法 | 改写后 |
|---|---|
| `this` / 隐式 this 成员 `x`（原有成员） | `__self.x`，`__self` = `(Foo)(object)this` |
| 原有静态成员 `S` | `global::Ns.Foo.S` |
| 新增实例字段 `f` / `o.f` | `FieldStore<T>.Ref(owner, key, init)`（返回 `ref T`，可读写、`+=`、`ref` 传参） |
| 新增静态字段 | `FieldStore<T>.Static(key, init)` |
| 新增实例方法 `M(a)` / `o.M(a)` | `Foo__HR{n}.M(__self 或 o, a)`（新方法统一生成为带 `__self` 参数的静态方法） |
| 嵌套类型的非限定引用 `Inner` | `global::Ns.Foo.Inner` |
| `nameof(...)` | 字符串常量 |
| `base.M()` | 保持（补丁类继承原基类，生成的是非虚调用） |
| 自身 field-like event 的调用 `E?.Invoke()` | `HR.EventField<T>(owner, typeof(Foo), "E")` |

   修改的方法去掉 `virtual/override/new/sealed`、去掉扩展方法的 `this` 修饰、去掉特性，统一 `public`，保留 `async/unsafe`。lambda、局部函数、迭代器、async 状态机由编译器生成在补丁类里，捕获的是补丁类型的 `this`，字段访问都已改写到 `__self`，所以没有问题。
6. 补丁类和方法带特性：`[PatchOf(typeof(Foo))]`、`[PatchMethod(原方法 metadata token)]`。Unity 侧不需要额外的映射表。
7. 改写器是 `IPatchRewriter` 流水线：内置规则按这个接口实现，外部插件 dll 可以追加规则。

## 3. 应用补丁（Unity 侧）

1. `Assembly.Load(dll, pdb)`。
2. 把补丁程序集里所有方法（含编译器生成的）的 MonoMethod `skip_visibility` 标志置位，再 JIT。否则访问原类型 private 成员会抛 FieldAccessException/MethodAccessException。
3. 对每个 `[PatchMethod]`：`Module.ResolveMethod(token)` 找到原方法，两边 `PrepareMethod` 后，在原方法机器码入口写跳转（x64：`mov rax, imm64; jmp rax`，12 字节）。之前已经跳到旧补丁的，直接改写成跳到新补丁。不需要调用原方法，所以不做 trampoline。
4. 广播 `IHotReloadListener.OnPatchApplied`，同时把结果写到 Console 和状态窗口。

## 4. 支持范围（v0.1）

支持：修改方法 / 属性访问器 / 索引器访问器的方法体（含 private 访问、partial、lambda、协程、async、base 调用、扩展方法）；新增方法；新增实例和静态字段（带初始值）。

不支持（报“需要全量编译”，其余改动照常生效）：构造函数与已有字段的初始值、方法签名变化后外部调用方、泛型类型与泛型方法、struct 的实例方法、运算符、新增类型 / 属性 / 事件、新增 Unity 消息方法（Update 等）、删除方法、继承关系与接口变化。

已知限制：Code Optimization 必须是 Debug（Release 下小方法会被内联，patch 不到调用方）；已经在跑的协程 / async 继续执行旧代码；新增字段不会序列化，也不显示在 Inspector。

## 5. 扩展点

| 位置 | 接口 | 用途 |
|---|---|---|
| Unity | `IHotReloadListener` | 补丁应用前后回调，例如刷新已打开的界面 |
| Unity | `HotReloadSettings.AssemblyFilter` | 决定哪些程序集参与（默认：源码在 Assets/ 下的程序集） |
| 服务 | `IPatchRewriter` | `PreProcess`（语义分析前改当前源码）与 `PostProcess`（补丁源码编译前再改一次）；dll 路径加到 `HotReloadService.RewriterPlugins` |

## 5.1 细节约定（实现时定下的）

- **累计补丁**：同一程序集只要改过的文件，之后每次都一起编译。上一版替换过、这一版没有的方法会恢复原实现（说明源码改回了 baseline）；返回空补丁时恢复该程序集全部方法。退出 Play 时全部还原。
- **baseline 过期**：进 Play 时比所属 dll 新的文件（可能改了但没编译，例如关了 Auto Refresh）不进 baseline，开局就按改动出一次补丁。只是保存过、内容没变的文件也会这样，结果是多一个等价补丁，无害。
- **partial**：每个部分各自生成 `partial` 补丁类，保留各自文件的 using；`[PatchOf]`、基类、`__self` 只放在第一个部分上。
- **调试**：`dotnet AirHotReload.Server.dll <config.json> --once <file...>` 对指定文件出一次补丁后退出。config 用 Play 期间 `Temp/AirHotReload/<session>/config.json`，补丁源码在同目录 `patch_<n>/`。

## 6. 后续（不在 v0.1）

耗时优化（常驻 Compilation 增量、引用元数据缓存）、Edit 模式热更、构造函数与新增类型、arm64 detour、断点调试支持。
