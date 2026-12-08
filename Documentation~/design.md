# Air Hot Reload 设计

Play 模式下改 C# 代码不触发域重载，保存后直接替换正在运行的方法。

## 1. 总体结构

```
Unity Editor（进程内，薄）                      dotnet 服务进程（Server~，重）
 HotReloadService（入口）                        AirHRServerMain（组装）
  ServerSupervisor：起停 / 重连 / 排队           ProjectModel：程序集清单、新文件归属、排除配置
  ├ 打开工程：写 config.json，启动服务  ──→    ├ 启动 / sync：SkeletonCache、BaselineStore、ExcludedAssembly 增量更新 → synced
  ├ 域重载后：重连，编译结果变了发 sync ──→    │   （都在 Library/AirHotReload/Cache，Play 外只留索引）
  ├ 进 Play 发 begin / 退 Play 发 end   ──→    ├ PlaySession：begin 回 begun，WarmupScheduler 后台从骨架建编译 → warm；end 释放
  ├ 收消息（本机 TCP，JSON 行）         ←──       ├ ChangeWatcher（只在 Play 里收改动）
  ├ PatchApplier → IPatchStage                   ├ PatchPipeline：AssemblyCompilation 换回完整树 → TreeEmitter 改写
  │   方法重定向 / VersionChain / VirtualDispatch ├ 编译补丁 dll + pdb 到 Temp
  ├ PatchReport：Console 输出                    │
  └ IHotReloadListener                            └ TcpChannel：patch / empty / error / skipped 消息
 协议 Editor/AirHRProtocol.cs：两边共用一份源码（服务端 csproj 链接编译）
 Runtime（仅编辑器平台）：AirHRFieldStore、Patch* 特性、AirHRRuntime 辅助函数
```

- Roslyn 只在外部进程里，Unity 里不放任何 Roslyn dll。
- 只在 Play 期间生效。依赖 Preferences › Script Changes While Playing = Recompile After Finished Playing，退出 Play 后 Unity 正常全量编译，补丁全部作废。
- 常驻：服务在打开工程时启动，跨 Play、跨域重载存活，进 Play 时预热早已做完。Unity 退出时服务跟着退出（监视父进程 pid，退出前也发 exit）。batch mode 与资源导入子进程不启动。
- 通信：服务只监听 127.0.0.1，端口由系统分配后写到 `Temp/AirHotReload/<session>/port`。Unity 连上后第一行发 `hello` + 口令（每次启动随机生成，放在 config 里）+ 协议版本（`AirHRProtocol.Version`），口令不对就断开，版本不对回 `fatal` 后断开；同一时刻只服务一条连接，新连接顶掉旧的。双向都是每行一条 JSON。不用 stdin/stdout：域重载后 Unity 接不回原来的管道，stdout 没人读还会写满阻塞。
- 生命周期（Unity 侧，状态存 SessionState：pid、端口、口令、session、服务端 dll 版本、重启次数、上次同步的戳）：
  - 域重载前只断开连接；重载后 pid 还活着、服务端 dll 没换就连回去。配置与各程序集 dll 修改时间算出的戳变了才发 `sync{config}`，没变（比如只是进 Play 触发的重载）不同步。
  - 服务端 dll 换了或连不上：能连上就发 `exit` 等旧进程退出（它锁着 dll，重新编译前必须退），再按需 `dotnet build`、启动新进程。连不上的旧进程不按 pid 杀（pid 可能被复用），Unity 退出时它自己会退。连续失败超过 3 次停用并报错，日志见同目录 `server.log`。
  - 进 Play 发 `begin{serial}`，服务端立即回 `begun`（id = serial），再后台预热；Unity 收到本轮的 `begun` 之前来的补丁一律丢弃，断线期间服务端攒着补发的消息里可能有上一轮 Play 的。退 Play 发 `end` 并还原全部方法；重连时不在 Play 也补发一次 `end`。
  - 没连上时发出的命令排队，连上后先 sync 再按顺序补发；服务端断开期间的消息最多攒 200 条，重连后补发。

## 2. 补丁生成（服务端）

补丁的输入只有两样：**当前源码** 和 **baseline**（上次 Unity 编译时的源码，等于当前已加载 dll 的源码；每次 sync 压缩存进缓存，见 5.2）。每个补丁都相对 baseline 累计生成，与前一个补丁无关。

1. 源码编译（语义分析用）：程序集**全部**源文件的当前版本 + 原程序集的全部引用，和 Unity 的编译是同一份输入，语义模型看到的就是正常编译看到的：别的文件里新增的方法、字段、类型、枚举值都绑得上，`base(...)` 绑到真正的基类。原 dll 以**只带别名**的引用挂在同一个编译里：它的类型不进全局命名空间，不和源码冲突，又和源码符号同属一个编译，可以直接比较签名、判断类型转换（`SymbolMap`）。导入全部元数据（`MetadataImportOptions.All`），原 dll 的 private 成员才对得上。
   - 每个程序集第一次出补丁（或预热）时从骨架缓存建立（`AssemblyCompilation`）：没改到的文件只放**骨架**（方法体 `{}`、表达式体 `=> default`，保留声明、字段初始值、常量、特性与行号），声明绑定结果与完整源码一致。改到的文件读磁盘换回完整语法树（新文件 Add，删掉的 Remove）。退出 Play 整个释放。
   - 要生成补丁的文件：改过的文件，加上其中 partial 类型的其他部分（传递闭包，同样换回完整树）。构造函数的替换体要用到各部分的初始值。
   - 补丁编不过时先看改过的文件在源码编译里有没有错误；有就报源码的错（改到一半、真写错了），Unity 编译也过不了，改好后自动重试。
2. 补丁编译：生成的补丁源码 + 原 dll + 原程序集的全部引用 + Runtime，开内部开关 `IgnoreAccessibility`（`RoslynAccess`），访问原类型的 private 成员。
   - 同名类型（CS0433，`TypeConflicts`）：原程序集在这里只是一个 dll 引用，又忽略了访问检查，正常编译不会撞的名字这里会撞（原程序集和它的引用里各有一个 public 同名类型；别的程序集里有 internal 同名类型，如 ImageSharp 自带的 `System.HashCode`）。每个引用都加一个 extern alias `__hr_refN`（保留 global）；补丁源码里类型名由 `SymbolMap.TypeName` 按符号写出，撞名的写成 `__hr_refN::全名`，用到的别名在文件开头声明。先按“在多个引用里出现的简单名”粗筛，绝大多数类型只花查名的时间。
3. 逐类型、逐成员对比 baseline（语法等价比较，忽略空白注释）：
   - 原 dll 里有、方法体变了 → **修改**，替换原方法的实现；
   - 原 dll 里没有 → **新增**；
   - 原 dll 里有、源码里删了 → 只处理还会被调用的：override 和 Unity 消息方法（见 3.4），签名变了的普通方法（见第 10 条）；
   - 没变 → 不进补丁（减少改写失败面）。
4. 生成补丁类：保留原文件的 using 与 namespace 结构，类型 `Foo`（class / struct）换成 `static partial class Foo__HR`。**补丁里的方法全是静态方法**，原来的实例成员第一个参数是对象 `__self`（class 传引用，struct 传 `ref`）。Mono x64 下第一个参数是引用的静态方法与实例方法调用约定相同（大 struct 返回值的隐藏指针也排在它后面），所以替换体能直接装到原方法入口上；修改、新增、新增 override 是同一种形态。补丁成员一律 `private`：签名里会出现原类型的 private 嵌套类型，`public` 会报 CS0051。
5. 成员访问分类：`SymbolMap.Classify` 对每个成员给出一个 `MemberAccess`，TreeEmitter 按它生成声明，BodyRewriter 按它改写访问处，命名统一取 `PatchNames`。

| 分类 | 是什么 | 补丁里的声明 | 访问处 |
|---|---|---|---|
| External | 引用程序集里的成员、局部函数、lambda | 无 | 原样（隐式实例成员补上接收者） |
| Local | 新增类型的成员 | 随类型整个编进补丁 | 原样 |
| Original | 原 dll 里有 | 改过才生成，带 `[AirHRPatchMethod(token)]` | 指回原类型 |
| Const | 新增常量（含新增的枚举值） | 无 | 内联编译期值 `((T)(值))` |
| Stored | 新增字段、自动属性、字段式事件 | 有初始值时生成初始值方法 `__hr_init_X()` | `AirHRFieldStore<T>.Ref/Static(...)` |
| Accessor | 新增计算属性 | `__hr_get_P(__self)` / `__hr_set_P(__self, value)` | 读改成 get 调用；`=`、复合赋值、`++/--` 改成 set 调用 |
| Method | 新增方法（含泛型方法） | 同名方法，实例方法第一个参数是 `__self` | `Foo__HR.M(o, a)`；方法组包成 lambda |
| Override | 新增 override（方法、计算属性） | 同 Method / Accessor，另带 `[AirHRPatchOverride]`，并在支持类里生成分发函数（见 3.4） | 原样，照常走虚调用 |
| Unsupported | 新增但暂不支持（见第 4 节） | 不生成，声明处告警 | 原样（编译报错时看告警） |

   改写的上下文用 `BodyScope` 区分：Instance（`this` → `__self`）、Constructor（同 Instance，readonly 字段与只读自动属性可写）、Static（没有 `this`）、NewType（新增类型自己的 `this`，原样）。
6. 方法体改写规则（依据源码编译的符号）：

| 原写法 | 改写后 |
|---|---|
| `this` / 隐式 this 成员 `x`（原有成员） | `__self.x` |
| 原有静态成员 `S` | `global::Ns.Foo.S` |
| 新增实例字段 `f` / `o.f` | `AirHRFieldStore<T>.Ref(owner, key, init)`（返回 `ref T`，可读写、`+=`、`ref` 传参） |
| 新增静态字段 | `AirHRFieldStore<T>.Static(key, init)` |
| 新增实例方法 `M(a)` / `o.M(a)` | `Foo__HR.M(__self 或 o, a)` |
| 本程序集的类型、嵌套类型 `Inner`、撞名类型 | 全名 `global::Ns.Foo.Inner`（补丁类不继承原类型，按简单名找不到；撞名的用 extern alias） |
| 新增常量 / 枚举值 `C` | `((T)(值))` |
| `nameof(...)` | 字符串常量 |
| `base.M(a)` / `base.P` / `base.P = v` | 支持类里的调用桩 `__hr_callN(__self, a)`，经 `AirHRRuntime.Base` 找实现（见 3.4） |
| 自身 field-like event 的调用 `E?.Invoke()` | `AirHRRuntime.EventField<T>(owner, typeof(Foo), "E")` |
| 构造函数里给 readonly 字段 / 只读自动属性赋值 | `AirHRRuntime.Writable(in __self.f) = v` / `AirHRRuntime.SetField(__self, typeof(Foo), "<P>k__BackingField", v)` |

   lambda、局部函数、迭代器、async 状态机由编译器生成在补丁类里，捕获的是 `__self` 参数。
7. 支持类 `__HR_Support`（每个补丁程序集一个，`[AirHRPatchSupport]`）：放 C# 源码里写不出来、要靠函数指针做的东西，TreeEmitter / BodyRewriter 按需登记，同一目标只生成一份。
   - 原方法的 `MethodBase` 静态字段：`AirHRRuntime.Method(typeof(T), "Name", typeof(P1)...)`。按名字和参数类型找，因为编译引用的可能是 reference assembly，token 和运行时对不上。
   - 调用桩：`static R __hr_callN(T __self, P1 p1...) => ((delegate*<T, P1, R>)入口)(__self, p1...)`。参数名、默认值、`params` 照抄目标方法，调用处的实参原样绑定。base 调用的入口取 `AirHRRuntime.Base`；构造函数链 `this(...)` / `base(...)`、签名转发到仍在的原有重载取 `AirHRRuntime.Entry`（`DirectCall`，不经过重载决议）。
   - 分发函数：`[AirHRPatchDispatch("__hr_mN")]`，形态同调用桩，入口取 `AirHRRuntime.Virtual`。
8. 构造函数：构造函数或任意实例字段 / 自动属性的初始值有改动时，替换该类型全部实例构造函数（初始值是编进每个构造函数的）。替换体 `__hr_ctor(__self, ...)` = 初始值 → `base(...)` 调用桩 → 方法体；`this(...)` 链的只调链上的构造函数。链调用的目标直接取源码编译里构造函数体的 `IOperation`（显式的 `this(...)` / `base(...)` 和隐式的 `base()` 都在里面）；编译器生成的无参构造函数没有语法可问，按零实参的重载规则取基类的无参构造函数，否则取唯一一个参数全可省的。
9. 改写器是 `IPatchRewriter` 流水线：内置规则按这个接口实现，外部插件 dll 可以追加规则。
10. 签名变化：改了参数或返回类型的方法，对比原 dll 是“新增一个、删掉一个”，没改的调用方还按旧签名调原方法。旧调用按位置原样传给新方法能确定接住时，旧方法的入口换成转发体 `__hr_forwardN_M`（`[AirHRPatchMethod(旧 token)]`）：
    - 接得住：同名、静态性相同、非泛型的方法里恰好一个满足：前面的参数 ref 种类相同、传值参数可隐式转换、ref 参数类型相同，多出来的参数都可选，返回值能当旧返回类型用（旧的返回 void 时不限）。实参落到 `params` 上的不算（展开与否有两种理解）。本程序集的类型按全名判同一类型，它们之间的隐式转换（派生类转基类）不判，算接不住。
    - 转发到新增方法调 `X__HR.M(__self, ...)`；转发到仍在的原有重载走 `DirectCall`，按名字调的话重载决议会落回旧方法自己。
    - 告警不转发：多个重载都接得住、新签名接不住（新增必填参数、删参数、调换顺序、返回类型不兼容）、接住的是虚方法（转发是非虚调用，会绕过 override）。同名方法一个都不剩算删掉，不处理（没改的调用方要还在用它，Unity 编译本来就过不了）；新签名本身不支持时只在它的声明处告警。
    - 只处理普通的非虚方法。override、显式接口实现、属性、构造函数的签名变化不在此列（构造函数的新增本来就不支持）。

## 3. 应用补丁（Unity 侧）

1. `Assembly.Load(dll, pdb)`。
2. 把补丁程序集里所有方法（含编译器生成的）的 MonoMethod `skip_visibility` 标志置位，再 JIT。否则访问原类型 private 成员会抛 FieldAccessException/MethodAccessException。
3. 对每个 `[AirHRPatchMethod]`（PatchApplier）：`Module.ResolveMethod(token)` 找到原方法，校验补丁方法是静态的、参数数 = 原参数数（+1 个对象），设为原方法的实现。
   跳转表在 MethodHooks，按机器码地址记（泛型类的引用类型实例共用一份代码），每个入口两层：
   - 实现层：原代码或替换体；
   - 分发层：可选的分发函数，分发不到时回到实现层。实现层是原代码时，原入口已被跳转覆盖，执行原代码走 trampoline：把入口处被覆盖的整条指令（≥12 字节）搬到可执行页里，后面接一个跳回原方法的跳转。只认 Mono JIT 方法开头出现的指令（push、mov/sub 这类 ModRM 运算、立即数装载），RIP 相对寻址和跳转一律拒绝，拒绝时这个 override 不生效并报错。
   跳转统一是 `mov rax, imm64; jmp rax`（12 字节）。
4. 新增 / 删除的 override（VirtualDispatch）：CLR 不能改已加载类型的虚表，于是在虚表实际指向的原方法 T 的入口上装分发函数。
   - 新增 override：`[AirHRPatchOverride("__hr_mN")]` 标出被覆盖的 T（补丁类型之上最近的实现）；T 的入口装分发函数。
   - 删掉的 override、删掉的 Unity 消息方法：没改的调用方（虚调用、Unity 引擎）还会进它的入口。分发函数带 `Removed = true`，调用落到基类的实现，没有就什么都不做（`AirHRRuntime.Nothing`）。
   - 查找（`AirHRRuntime.Virtual`）：从对象实际类型往上到 T 所在类型，第一个新增 override 胜出；都没有就执行 T 当前的实现；T 被删时继续往上找。只看新增 override 就够：虚表能进到 T，说明实际类型到 T 之间没有别的原有 override（删掉的有自己的分发函数）。原有代码里的 base 调用是对 T 的非虚调用，也进分发函数，按同一规则找到的仍是对的实现。
   - `base.M()`（`AirHRRuntime.Base`）：从调用所在类型的基类往上，新增 override 优先，否则是该类型声明的实现（实现层，不经过分发函数，避免分发回自己）。
   - 方法身份：虚方法按基定义（module + token，泛型各实例相同），Unity 消息方法按名字和参数。查找结果按 (实际类型, 入口方法) 缓存，每次应用补丁清空。
   - 只覆盖工程程序集里的方法：`object.ToString` 这类引用程序集方法调用太频繁，不装分发函数。
5. 版本链（VersionChain）：每个补丁都重新生成新增方法和新增类型，旧补丁里的版本仍可能被调用（旧补丁创建的委托、旧补丁 new 出来的新增类型实例）。同名同签名的方法按出现顺序成链，新版本到来时之前所有版本的实现层都指向它。
   - 参与：新增类型的全部方法与实例构造函数；补丁类上不带 `[AirHRPatchMethod]` 的静态方法（新增方法、新增 override、新增属性的 get/set、初始值函数）。
   - 不参与：补丁类上的替换体（已按 token 指向原方法）、支持类、编译器生成的闭包/状态机类型、委托类型、泛型定义（含新增的泛型方法）。
   - 新增类型的实例方法要求两版字段布局一致（字段名、类型名、顺序），否则旧实例保持旧代码并告警一次。
6. 广播 `IHotReloadListener.OnPatchApplied`，同时把结果写到 Console 和状态窗口。

## 4. 支持范围

支持，Play 实测过：
- 修改方法 / 属性访问器的方法体（含 private 访问、partial、lambda、协程、base 调用、扩展方法、显式接口实现）；struct 的实例方法。
- 修改构造函数、实例字段与只读自动属性的初始值（只影响之后新建的对象，含 readonly 字段）。
- 跨文件使用新增成员：一个文件新增的方法、静态字段、嵌套枚举的新值，在另一个文件里调用（TestTarget 实测）；Game 的真实改动（31 个文件，含跨文件调用新增方法、新增字段、新增配置字段）服务端编译验证过。
- 源码本身有编译错误时报源码的错误位置，改好后自动重试。
- 新增泛型方法。
- 新增 override（方法、计算属性，含泛型基类 `ViewController<T>` 的方法）；删掉 override；删掉 Unity 消息方法（Update）。

支持，服务端编译验证过、Play 未实测：
- 修改索引器访问器、运算符、async 方法；构造函数的 `base(...)` 带参（含命名参数、默认值）/ `this(...)` 链。
- 新增方法、新增实例和静态字段（带初始值）、新增类型（顶层 / 嵌套 / 新文件）、新增属性（自动属性、计算属性、静态属性、复合赋值）、新增字段式事件、新增常量。
- 方法签名变化后没改的调用方：能确定映射时转发到新签名（末尾加默认参数、参数类型放宽、删掉的重载由仍在的重载接住；含静态方法、ref 参数），规则见 2.10。
- 引用之间的同名类型（CS0433），见第 2 节第 2 步。

不支持（报“需要全量编译”，其余改动照常生效）：
- 泛型：修改泛型方法、修改泛型类型里的方法；泛型类型里新增成员；新增泛型方法的 override。
- 新增：构造函数、运算符、索引器、自定义 add/remove 事件、显式接口实现、struct 的实例成员、自动属性的 override、覆盖引用程序集方法的 override（如 `ToString`）。
- 新增非 override 的 Unity 消息方法（`Update` 等）：新方法只在补丁类上，原类型上没有这个方法，Unity 调不到它。绕法：进 Play 前先写好空方法，之后改它的方法体。
- 静态构造函数与静态字段的初始值（类型已经初始化过）、析构函数、接口 / record 里的改动、自定义事件的 add/remove 改动。
- 新增类型继承 UnityEngine.Object、继承关系与接口变化。
- 签名变化里映射不确定的（多个重载都接得住、新增必填参数、删参数或调换顺序、返回类型不兼容、接住的是虚方法）：告警，没改的调用方跑旧代码。

已知限制：Code Optimization 必须是 Debug（Release 下小方法会被内联，patch 不到调用方）；已经在跑的协程 / async 继续执行旧代码；新增字段不会序列化，也不显示在 Inspector；新增 override 的方法每次虚调用多一次查找（有缓存）。

## 5. 扩展点

| 位置 | 接口 | 用途 |
|---|---|---|
| Unity | `IHotReloadListener` | 补丁应用后回调（`AirHRPatchInfo`：替换 / 恢复的方法、新增类型、ChangedTypes、Notices），例如刷新已打开的界面 |
| Unity | `UserSettings/AirHotReload.json` | 唯一的设置来源：`enabled` `verbose` `exclude`（源文件 glob）`excludeAssemblies` `rewriterPlugins` `unityMessages`；菜单「打开设置文件」生成默认文件 |
| Unity | `HotReloadSettings.AssemblyFilter` | 代码钩子：决定哪些程序集参与（默认：源码在 Assets/ 下的程序集），之后再按 `excludeAssemblies` 排除 |
| 服务 | `IPatchRewriter` | `PreProcess`（语义分析前改当前源码）与 `PostProcess`（补丁源码编译前再改一次）；dll 路径写进设置文件 `rewriterPlugins` 或加到 `HotReloadSettings.RewriterPlugins` |

## 5.1 细节约定（实现时定下的）

- **累计补丁**：同一程序集只要改过的文件，之后每次都一起编译。上一版替换过、这一版没有的方法会恢复原实现（说明源码改回了 baseline）；分发函数按最新补丁整体重装。返回空补丁时恢复该程序集全部方法。退出 Play 时全部还原、释放 trampoline。
- **baseline 与 dll 对齐**：sync 时读 dll 旁 portable pdb 里每个源文件的 SHA256（编译时读到的原始字节），文件内容和它一致才收进 baseline；不一致（编译后又改过）保留上次一致的版本，只出真正改了的成员；从没对上过的（编译后新建的文件）不在 baseline 里，开局按改动出一次补丁（全部成员算改动），不报“某类改动不支持”的告警（无从判断）。不按修改时间判断：Unity 按内容决定是否重编，只保存没改、改了又改回的文件不会重编，dll 的修改时间不动。进 Play 时和 baseline 修改时间 / 大小不一致的文件按改动处理，内容和 baseline 一样的跳过。
- **partial**：每个部分各自生成 `partial` 补丁类，保留各自文件的 using；`[AirHRPatchOf]`、构造函数、删除检查只在第一个部分上做，跨文件的初始值与构造函数按节点所在的树取语义模型。
- **预处理指令**：源码编译用原始的树（含 `#if`）；生成的补丁源码去掉指令和失效代码，成员拆开后 `#if` / `#endif` 不再配对。
- **断点调试**（LineDirectives）：补丁 pdb 的序列点和原程序集 pdb 一致（文件、起止行列），原文件里下的断点命中补丁方法。改写时给会生成序列点的语法标上它在原文件里的序列点范围（规则照 Roslyn：复合语句只到头部，字段初始值从修饰符起，switch 表达式从 `switch` 起，隐式 `base()` / `object()` 在构造函数头上等），出补丁源码时每个点另起一行写 `#line (起行,起列)-(止行,止列) 偏移 "原文件"`：点恰好从偏移列开始时 Roslyn 直接用这个范围，和改写后的代码多长无关。其余来自源码的记号尽量放回原行原列，签名和胶水代码 `#line hidden`；文件头 `#pragma checksum` 写原文件 SHA256。范围 `#line` 是 C# 10 的写法，Roslyn 4.8 不按语言版本拦，补丁照样按 C# 9 编译。只改记号之间的空白，插值字符串整体原样输出（插值洞里的 lambda 只保证行）。补丁方法是静态的，监视窗口里 `this` 要写成 `__self`。验证：bench 出补丁后逐点比对原 pdb（Game 17 个文件约 6000 个点零差异）。
- **调试**：`dotnet AirHotReload.Server.dll <config.json> --once <file...>` 对指定文件出一次补丁后退出。config 用服务启动时写的 `Temp/AirHotReload/<session>/config.json`（同步过就用同目录的 `sync.json`），补丁源码在同目录 `patch_<n>/`。
- **回归测试**：`Tests~/regress.py`（补丁源码与 golden 逐字比对，`--exclude` 测排除配置）、`Tests~/resident_test.py`（常驻协议），用法见 `Tests~/README.md`。
- **回归用例**：`TestTarget/Fixtures~/*.cs`。Unity 不编译 `~` 目录，服务端把它们当成 Play 中新建的文件，`--once` 跑一遍看补丁能否编译、告警是否符合预期；`CrossFile.cs` 要和 `NewMembers.cs` 一起跑。Play 实测：`TestTarget/Sample.cs` 里的 Animal / Dog / Puppy / Cat（虚调用）、Counter（构造函数）、Vec（struct）、Greeter（显式接口）、Ticker（Unity 消息），改完调 `SampleProbe.Run()`。
- **耗时**：`--bench <次数> [--one] [--warm] <file...>`，baseline 换成假的让文件看起来被改过（默认全部成员算改动，`--one` 只改一个方法），`--warm` 先预热。代码在 Bench.cs，正式流程不含 bench 分支。
- **预热**：回 `begun` 之后，后台从骨架缓存建好最大程序集的源码编译，再对一个约 16KB 的真实文件走一遍完整出补丁（不占补丁编号、全部成员算改动、不落盘），首个补丁不再付解析、声明绑定与 JIT 的时间。预热没做完时来的补丁要等它做完。服务进程优先级 BelowNormal，不和 Unity 抢 CPU。

## 5.2 缓存与内存

- 缓存目录 `Library/AirHotReload/Cache/<程序集>/`（config.cacheDir），跨 Unity 重启保留：
  - `skeleton.bin`：每个源文件的骨架 + partial 类型名，按修改时间 + 大小判断过期；宏 / 语言版本 / 改写插件变了整份作废。sync 时过期的现场重新生成（约 1 ms / 文件），首次全量在启动后后台完成。生成时方法体只按原文数换行、不展开体内节点（耗时大头是解析与建节点的分配和 GC，读盘全量只占约 0.2 s）。
  - `baseline.bin`：每个源文件 Brotli 压缩的文本，内存只留索引（路径 → 修改时间、大小、pdb 哈希、偏移），用到哪个解压哪个。
  - `excluded.dll` + `excluded.key`：排除配置命中的文件编成的元数据程序集（`ExcludedAssembly`），只在这些文件变了时后台重编，没编好之前照常用骨架。启用前检查 partial 类型不跨排除边界、排除的文件能单独编译，不满足就整组不排除并记日志。Play 中改到排除的文件回 `skipped`，提示全量编译后生效。补丁里这部分类型按外部类型写全名（`SymbolMap.IsExcluded`）。
- 当前文本不缓存：用时读盘，比较先看修改时间 + 大小。
- 生命周期：Play 外只留索引；`begin` 后建编译；`end` 释放编译、baseline 成员表、引用缓存，`GCCollectionMode.Aggressive` 把空闲内存还给系统。
- **代价（Game：5519 个文件，16 核，未排除 Protobuf）**：sync 无变化约 250–300 ms，改一个文件约 350–430 ms；Play 外工作集约 110 MB（托管堆 35–40 MB），退出 Play 后约 180 MB；begin 50 ms 回 `begun`，后台预热约 4 s，预热后工作集约 470 MB；预热后单文件改动出补丁 40–70 ms。首次建缓存（全部程序集）约 5–6 s：Unity 启动服务时设 `DOTNET_GCgen0size=128MB`（只认环境变量），默认 gen0 预算下约 8 s；代价是 Play 预热峰值多约 45 MB，Play 外不变。--bench 单进程（不预热）：排除 Protobuf 前后内存 490 → 400 MB。

## 6. 后续

Edit 模式热更、arm64 detour（TODO，另换环境实现）、断点调试的 IDE 实测（Rider 挂 Unity）。补丁后刷新已打开的界面由业务侧实现 IHotReloadListener，插件只提供通知。
