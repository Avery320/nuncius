# Nuncius

Nuncius 是用來在 Rhino／Grasshopper 與 Torquetum Asterism 之間交換幾何和資料樹的 Grasshopper 外掛。

Nuncius is a Grasshopper plugin for exchanging geometry and data trees with Torquetum Asterism.

## Structure

```text
.
├── README.md                                # 建置、安裝和元件使用說明
├── LICENSE                                  # MIT 授權
├── tor-api/                                 # Torquetum API submodule，提供共用 Schema 和樣本
├── src/
│   └── Nuncius/
│       ├── Nuncius.csproj                   # 外掛組件與 SDK 參考設定
│       ├── NuncAssemblyInfo.cs           # 外掛名稱、識別碼與作者資訊
│       ├── ConnectToTorquetum.cs            # 以配對碼建立或關閉 Project 連線
│       ├── SendGeometry.cs                  # 送出完整幾何樹並追蹤寫入回執
│       ├── ReadGeometry.cs                  # 接管待收 Collection 後確認收件
│       ├── GeometryCollectionComponents.cs  # Build 與 Unpack 元件
│       ├── NuncAsyncComponent.cs         # 共用非同步請求與文件生命週期
│       ├── NuncClient.cs                 # Tor API 配對、Project 狀態及 HTTP 錯誤
│       ├── NuncClient.Geometry.cs        # 幾何收發、修訂比對和回執
│       ├── ProjectSession.cs                # 文件層級連線和 Project 型別
│       ├── NuncCollection.cs             # Grasshopper Collection 型別與持久化
│       ├── GeometryCollection.cs            # 共用 Schema 的欄位規則與幾何驗證
│       ├── GeometryCollectionConverter.cs   # Rhino 幾何、資料樹和長度單位換算
│       ├── RhinoStepGeometry.cs             # Rhino STEP 資料的讀寫與檔頭處理
│       ├── ComponentIcons.cs                # 元件圖示載入
│       └── Icons/                           # 嵌入 GHA 的 PNG 與對應的 SVG 原稿
└── tests/
    └── Nuncius.Checks/
        ├── Nuncius.Checks.csproj            # 命令列驗收專案
        └── Program.cs                       # 格式、單位、資料樹和本機收發驗收
```

## Components

所有元件都在 Grasshopper 的 **Nuncius** 分頁。

| 分組 | 元件 | 輸入 | 輸出 | 功能 |
| --- | --- | --- | --- | --- |
| Session | [Connect to Torquetum](src/Nuncius/ConnectToTorquetum.cs) | Pairing Code、Connect | Project、Status | 以單次配對碼建立目前 Grasshopper 文件的連線。 |
| Convert | [Build Geometry Collection](src/Nuncius/GeometryCollectionComponents.cs) | Geometry | Collection、Diagnostics | 依 Rhino 文件的模型單位將幾何換算成公尺，並保留資料樹。 |
| Convert | [Unpack Geometry Collection](src/Nuncius/GeometryCollectionComponents.cs) | Collection | Geometry、Diagnostics | 將公尺換回 Rhino 文件的模型單位，保留分支與資料位置。 |
| Exchange | [Send Geometry](src/Nuncius/SendGeometry.cs) | Project、Collection、ID、Send | Status | 按 Send 將一棵幾何樹送到相同 ID，供 Asterism 讀取。 |
| Exchange | [Read Geometry](src/Nuncius/ReadGeometry.cs) | Project、ID、Read | Collection、Status | 按 Read 取得對應 Asterism Geometry Output 最近一次送出的結果。 |

## 建置與安裝

使用能建置 `net7.0` 的 .NET SDK。專案建置時透過 NuGet 取得固定版本的 Rhino 8.6 SDK，執行時由 Rhino 提供 Grasshopper 與 RhinoCommon。執行外掛需要 Rhino 8 的 .NET Core 模式。

```sh
git clone --recurse-submodules https://github.com/Avery320/nuncius.git
cd nuncius
dotnet build src/Nuncius/Nuncius.csproj --configuration Release
```

已有 checkout 時，先執行 `git submodule update --init`。建置會把固定版本的幾何 Schema 嵌入 `Nuncius.gha`，供離線欄位驗證使用。

將 `src/Nuncius/bin/Release/net7.0/Nuncius.gha` 放到 Grasshopper 的第三方元件目錄，或執行 Rhino 的 `GrasshopperDeveloperSettings` 加入建置目錄。重啟 Rhino 並開啟 Grasshopper 後，就能從 **Nuncius** 分頁加入元件。 [McNeel 的 Grasshopper 元件目錄說明](https://developer.rhino3d.com/api/gh1/type/grasshopper.kernel.gh-pluginfoldertype/)

由 Alidade 升級時，請以 `Nuncius.gha` 取代舊外掛，並在原本的 Connect to Torquetum 元件使用新配對碼配對一次。

## 幾何收發

Rhino 與提供 **Tor API V0.0** 的 Torquetum Desktop 或本機 Web 須在同一台電腦執行。獨立 Project 可讀寫，LAN 共享 Project 完成同步後可讀取。
Project Settings 允許先完成配對，收發幾何前須將該 Project 開啟至 Studio。開啟後可使用 Connect to Torquetum 的 **Refresh status** 更新就緒狀態。

1. 首次在 Torquetum 的 **Project Settings → External Connections** 按 **Copy**，將單次配對碼貼到 Grasshopper Panel。把 Panel 接到 **Connect to Torquetum** 的 **Pairing Code**，將 **Connect** 切成 `True`。用 **Project** 輸出連接收發元件，並儲存 Grasshopper 定義以保留同一個連線元件。
2. **Grasshopper → Asterism。** 把 Rhino 幾何接到 **Build Geometry Collection**，再將 **Collection** 接到 **Send Geometry**。填入 **ID** 後用 Grasshopper Button 觸發 **Send**。顯示 **Sent** 後，在 Asterism 以同 ID 的 **Geometry Input** 按 **Read**，即可更新下游。Geometry Input 可以在發送後才建立。
3. **Asterism → Grasshopper。** 將幾何接到 **Geometry Output**，並在 **Geometry Output** 與 **Read Geometry** 填入相同的 **ID**。在 Asterism 按 **Send**，再用 Grasshopper Button 觸發 **Read**。把讀回的 **Collection** 接到 **Unpack Geometry Collection** 還原成 Rhino 幾何。

要驗收往返，可將 **Geometry Input** 接到 **Geometry Output**，並關閉兩個節點上的 Flatten、Graft、Simplify 資料樹設定。Geometry Input 的輸出端設定與 Geometry Output 的輸入端設定會影響實際交換的資料樹。在 Asterism 要把幾何存入 Station 時，使用 **Bake**。

Nuncius 在目前電腦上記住這個元件的授權。重新開啟同一個 Torquetum Project 和 Grasshopper 定義後，**Connect** 開啟時會恢復連線。若 Grasshopper 先開啟，在 Torquetum 開好專案後重開 **Connect** 即可。重連密鑰存於目前使用者的本機資料，Grasshopper 定義保存用來識別連線的元件 ID。要撤銷時，在 Torquetum 的 **External Connections** 按該授權的 **Revoke**。

Build 與 Unpack 可離線操作，會讀取 Grasshopper 定義所關聯的 Rhino 文件模型單位。Tor API 以公尺交換，Torquetum 依專案設定顯示尺寸。交換會保留分支路徑、分支內順序、空分支和 null 槽。圖塊、點雲和不連通的 BRep 會在原分支展開，每個展開項目依序放在原項目的位置。

兩個方向都以 ID 暫存最近一次成功送出的資料。接收端接管資料後，專案清除該版暫存。上游改動後可用同一 ID 再按 **Send → Read**。若發送結果未確認，對同一份 Collection 再按 **Send** 時會先查原回執。

## Rhino 幾何轉換

同一份 Collection 可混合下列各種幾何。Tor API 定義交換用的 JSON 欄位和限制。 [Tor API 幾何格式](https://github.com/Avery320/torquetum-api#幾何格式)

| Rhino 來源 | Collection 格式 | 讀回 Rhino |
| --- | --- | --- |
| 點、直線、平面、盒 | `point`、`line`、`plane`、`box` | 點、直線、平面、盒。 |
| 矩形、折線、可提取精確頂點的直線組合 | `polyline` | 保留頂點與閉合狀態。原本線段參數等分時也保留原參數範圍。 |
| 圓、圓弧、橢圓、其他曲線 | `polyline` | Rhino 依來源文件的距離與角度容差取樣，還原為開放或閉合折線。無來源文件時以 0.1 mm 和 1° 為預設。 |
| Mesh | `triangle-mesh` | 三角 Mesh。Rhino 將四邊面三角化，交換格式保留頂點位置與三角面索引。 |
| Grasshopper Group | `group` | 原生 Group。保留群組所在的分支與項目位置、成員順序和巢狀群組。可用 Grasshopper 的 Ungroup 拆開。 |
| Surface、Extrusion、BRep、SubD | `brep-step` | Rhino BRep。SubD 先由 Rhino 轉為 BRep。不連通的 BRep 拆為獨立的面、殼或實體。 |
| 點雲 | `point` | 依來源點雲的順序傳送各點的位置。 |
| Rhino 圖塊 | 依成員幾何而定 | 套用圖塊和巢狀圖塊的變換後，還原展開的幾何。圖塊定義須存在於關聯的 Rhino 文件。 |

Build 與 Unpack 在轉換成功後直接輸出。遇到無法轉換的項目，會拒絕整份資料樹並在 **Diagnostics** 顯示原因、原分支和從 0 起算的項目位置。修正後再按 **Send → Read**，同 ID 上一次成功送入 Asterism 的資料會保留到新傳輸成功。

## 本機驗收

下方使用 `tor-api/` submodule 中的 V0.0 樣本，以及 macOS 上 Rhino 8 隨附的 .NET 執行檔。 [Torquetum API](https://github.com/Avery320/torquetum-api)

```sh
dotnet build tests/Nuncius.Checks/Nuncius.Checks.csproj -c Release --warnaserror
nunc_rhino_resources="/Applications/Rhino 8.app/Contents/Frameworks/RhCore.framework/Versions/A/Resources"
"$nunc_rhino_resources/dotnet/$(uname -m)/dotnet" tests/Nuncius.Checks/bin/Release/net7.0/Nuncius.Checks.dll \
  src/Nuncius/bin/Release/net7.0/Nuncius.gha tor-api/fixtures/geometry-collection-basic.json
```

驗收程式會從同目錄讀取混合 STEP 與巢狀 Group 樣本，檢查 V0.0 格式、資料樹、單位往返和 Group 轉換。驗收 HTTP 時，將 ID 皆為 `fixture` 的 Geometry Input 與 Geometry Output 相連，執行指令時帶上 `--exchange` 並貼上獨立 Project 的配對碼。每次程式提示後，在 Asterism 依序按 **Read → Send**，再回到終端機按 Enter。驗收會檢查同 ID 更新為 1493 mm 與混合 STEP 形狀的讀回結果。

## 授權

本專案採用 [MIT License](LICENSE)。
