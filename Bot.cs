using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using TSLib;
using TSLib.Full;
using TSLib.Scheduler;

class Settings {
 public string Server {get;set;}="";
 public string Channel {get;set;}="";
 public string Name {get;set;}="小调点歌台";
 public string Folder {get;set;}="Music";
 public string Owner {get;set;}="";
 public bool PublicRequests {get;set;}=true;
 public bool AskPasswords {get;set;}
 public string Online {get;set;}="auto";
 public int Volume {get;set;}=35;
 public bool BareTitle {get;set;}=true;
 public void Save(){
  File.WriteAllText("settings.tmp",JsonSerializer.Serialize(this,new JsonSerializerOptions{WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}));
  File.Move("settings.tmp","settings.json",true);
 }
}
partial class DJ {
 static Settings cfg=new();
 static string pin=System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000,1000000).ToString();
 static string Bin(string file)=>Path.Combine(AppContext.BaseDirectory,file);
 static string Key(string s)=>Regex.Replace(s.Normalize(NormalizationForm.FormKC).ToLowerInvariant(),@"[^\p{L}\p{N}]","");
 record Song(string Title,string Path,string Video=null,long Cloud=0,bool Sound=false);
 Song[] songs=Array.Empty<Song>();
 readonly Queue<Song> queue=new();
 readonly object gate=new();
 volatile bool paused,closed;
 CancellationTokenSource playing;
 string current="";
 TsFullClient client;
 DedicatedTaskScheduler scheduler;
 static bool online=>cfg.Online=="auto";
 void Scan(){
  songs=Directory.EnumerateFiles(cfg.Folder,"*",new EnumerationOptions{RecurseSubdirectories=true,AttributesToSkip=FileAttributes.ReparsePoint|FileAttributes.System|FileAttributes.Hidden,IgnoreInaccessible=true})
  .Where(f=>Regex.IsMatch(f,@"\.(mp3|wav|flac|aac|m4a|opus|ogg|wma)$",RegexOptions.IgnoreCase))
  .Select(f=>new Song(Path.GetFileNameWithoutExtension(f),Path.GetFullPath(f))).OrderBy(x=>x.Title).ToArray(); IndexLists();
 }
 Song[] Search(string q,bool exact){
  string k=Key(q);
  if(k=="")return Array.Empty<Song>();
  var found=songs.Where(x=>Key(x.Title)==k).ToArray();
  if(found.Length>0)return found;
  found=songs.Where(x=>Regex.Split(x.Title,@"\s+[-–—]\s+").Skip(1).Any(y=>Key(y)==k)).ToArray();
  if(found.Length>0||exact)return found;
  var words=Regex.Split(q,@"\s+").Select(Key).Where(x=>x!="").ToArray();
  return songs.Where(x=>words.All(w=>Key(x.Title).Contains(w))).Take(6).ToArray();
 }
 static readonly string[] HelpPages={
  "♪ 1/2　点歌与歌单\n"+
  "/help　查看全部指令\n"+
  "/p 晴天　自动搜歌播放，本地优先\n"+
  "/p 周杰伦 晴天　指定歌手搜索\n"+
  "/list 周杰伦　生成周杰伦合集，最多 12 首\n"+
  "/list 林俊杰　生成林俊杰合集\n"+
  "/wy 3778678　播放网易云热歌榜\n"+
  "/wy 周杰伦　搜索网易云歌单\n"+
  "/sc 晴天　指定 SoundCloud 搜索\n"+
  "/list　查看本地歌单\n"+
  "/songs 1　查看本地曲库第 1 页",
  "♪ 2/2　播放控制\n"+
  "/next　下一首\n"+
  "/q　查看播放队列\n"+
  "/loop all　列表循环\n"+
  "/loop one　单曲循环\n"+
  "/loop off　关闭循环\n"+
  "/shuffle　随机打乱待播队列\n"+
  "/pause　暂停播放\n"+
  "/resume　继续播放\n"+
  "仅管理员\n"+
  "/stop　停止并清空队列\n"+
  "/vol 35　设置音量为 35%\n"+
  "/reload　刷新本地曲库"
 };
 DateTime nextHelp;
 void ShowHelp(){
  if(DateTime.UtcNow<nextHelp)return;
  nextHelp=DateTime.UtcNow.AddSeconds(3);
  foreach(var page in HelpPages)Say(page);
 }
 void Say(string s){
  if(closed)return;
  s=s.Replace('[','【').Replace(']','】');
  if(s.Length>240)s=s.Substring(0,240)+"…";
  Console.WriteLine(s);
  if(client!=null)_=scheduler.InvokeAsync(async ()=>{
   if(!closed && client.Connected){var r=await client.SendChannelMessage(s); if(!r.Ok)Console.WriteLine(r.Error);}
  });
 }
 DateTime lastScan;
 const int Limit=200;
 string mode="off";
 string ModeLabel=>mode=="one"?"单曲循环":mode=="all"?"列表循环":"顺序播放";
 Dictionary<string,List<Song>> lists=new(StringComparer.OrdinalIgnoreCase);
 void IndexLists(){
  lists.Clear();
  foreach(var song in songs){
   var names=Path.GetRelativePath(cfg.Folder,song.Path).Split(Path.DirectorySeparatorChar).SkipLast(1).ToList();
   var parts=Regex.Split(song.Title,@"\s*[-–—]\s*",RegexOptions.None);
   if(parts.Length>1&&!int.TryParse(parts[0],out _))names.Add(parts[0]);
   foreach(var name in names.Distinct(StringComparer.OrdinalIgnoreCase)){
    if(Key(name)=="")continue;
    if(!lists.TryGetValue(name,out var set))lists[name]=set=new();
    set.Add(song);
   }
  }
 }
 void Finish(Song song,bool completed){
  if(!closed&&completed){
   if(mode=="one"){Next(song);return;}
   if(mode=="all")queue.Enqueue(song);
  }
  Next();
 }
 void Message(string uid,string msg){
  lock(gate){
   if(closed)return;
   msg=msg.Trim();
   if(Regex.IsMatch(msg,@"^music\s*[:：]",RegexOptions.IgnoreCase))return;
   bool identified=!string.IsNullOrWhiteSpace(uid);
   if(cfg.Owner==""&&Regex.IsMatch(msg,@"^绑定\s*\d{6}$")){
    if(identified&&msg.EndsWith(pin)){cfg.Owner=uid;try{cfg.Save();}catch{cfg.Owner="";throw;}Say("已绑定管理权限，发 /help 查看命令。");}
    else Say("绑定失败，请检查窗口中的验证码和身份。");
    return;
   }
   bool owner=identified&&uid==cfg.Owner;
   if(!owner&&!cfg.PublicRequests)return;
   var split=Regex.Split(msg,@"\s+");
   string cmd=split[0].ToLowerInvariant();
   string arg=msg.Substring(split[0].Length).Trim();
   if(cmd.StartsWith("!")||cmd.StartsWith("／"))cmd="/"+cmd.Substring(1);
   switch(cmd){
    case "/wy":LoadList(arg,true);return;
    case "/help":case "/h":case "点歌帮助":
     ShowHelp();return;
    case "/queue":case "/q":case "/now":case "队列":
     Say(ModeLabel+" · "+(current==""?"空闲":(paused?"暂停中 · ":"当前 · ")+current)+" | 等待 "+queue.Count+" 首 "+string.Join(" / ",queue.Take(5).Select(x=>x.Title)));return;
    case "/pause":case "暂停":case "/resume":case "继续":
     if(playing==null){Say("没有正在播放的歌曲，用 /p 歌名 点歌。");return;}
     paused=cmd is "/pause" or "暂停";Say(paused?"已暂停，发 /resume 继续":"继续播放");return;
    case "/next":case "/n":case "/skip":case "切歌":case "下一首":
     if(playing==null){Say("当前没有歌曲。");return;}
     if(playing.IsCancellationRequested)return;
     if(mode=="one"||queue.Count==0)mode="off";
     if(mode=="all")queue.Enqueue(active);
     playing.Cancel();paused=false;Say(queue.Count==0?"已跳过，队列为空。":"已切歌");return;
    case "/loop":case "循环":
     string val=arg.ToLowerInvariant() switch{
      "单曲" or "单曲循环" or "one"=>"one","列表" or "列表循环" or "all"=>"all",
      "关闭" or "关" or "off"=>"off",""=>mode=="off"?"one":mode=="one"?"all":"off",_=>null};
     if(val==null){Say("用 /loop one 单曲、/loop all 列表、/loop off 关闭");return;}
     mode=val;Say("已设置 · "+ModeLabel);return;
    case "/shuffle":case "随机":
     var rest=queue.ToArray();Random.Shared.Shuffle(rest);queue.Clear();
     foreach(var t in rest)queue.Enqueue(t);Prepare();Say("已打乱待播队列，共 "+rest.Length+" 首。");return;
    case "/stop":case "停止":case "/vol":case "音量":case "/reload":case "刷新曲库":
     if(!owner){Say("此命令仅限管理员，切歌请用 /next。");return;}
     if(cmd is "/stop" or "停止"){mode="off";queue.Clear();DropAhead();loading?.Cancel();playing?.Cancel();paused=false;Say("已停止并清空队列");return;}
     if(cmd is "/reload" or "刷新曲库"){Scan();Say("曲库已刷新，共 "+songs.Length+" 首。");return;}
     if(int.TryParse(arg,out int n)&&n>=0&&n<=100)cfg.Volume=n;
     Say("音量 "+cfg.Volume+" · /vol 0 到 100");return;
   }
   bool request=cmd is "/sc" or "/p" or "/play" or "点歌";
   bool list=cmd is "/list" or "/playlist" or "歌单";
   if(request||list||cmd=="/songs"){
    if(DateTime.UtcNow>lastScan.AddSeconds(3)){Scan();lastScan=DateTime.UtcNow;}
   }else if(!cfg.BareTitle||cmd.StartsWith("/")||msg.Length>100)return;
   if(cmd=="/songs"){
    int page=int.TryParse(arg,out int x)?Math.Clamp(x,1,Math.Max(1,(songs.Length+7)/8)):1;
    Say($"曲库 {songs.Length} 首 · 第 {page} 页 · /songs 页码\n"+string.Join(" / ",songs.Skip(8*(page-1)).Take(8).Select(t=>t.Title)));return;
   }
   if(list){
    if(arg==""){Say(lists.Count==0?"在线合集 /list 周杰伦 · 网易云歌单 /wy 名称或ID · 暂无本地歌单。":"歌单 · /list 名称 播放\n"+string.Join(" / ",lists.Take(12).Select(p=>p.Key+" ("+p.Value.Count+")")));return;}
    if(!lists.TryGetValue(arg,out var set)&&!lists.TryGetValue(Regex.Replace(arg,"歌单$","").Trim(),out set)){
     LoadList(arg,false);return;
    }
    int added=Math.Min(set.Count,Limit-queue.Count);
    if(added<=0){Say("队列已满");return;}
    foreach(var item in set.Take(added))queue.Enqueue(item);
    Say($"歌单 · {arg} 已加入 {added}/{set.Count} 首"+(mode=="one"?"，发 /loop off 退出单曲循环。":""));
    if(playing==null)Next();else Prepare();return;
   }
   string q=request?arg:msg;
   if(q.Length>100||Key(q)==""){if(request)Say("请发 /p 歌名，例如 /p 试音");return;}
   var hits=cmd=="/sc"?Array.Empty<Song>():Search(q,!request);
   if(!request&&hits.Length!=1)return;
   if(hits.Length>1){Say("请发更完整的歌名 · "+string.Join(" / ",hits.Take(5).Select(x=>x.Title)));return;}
   if(hits.Length==0&&(!online||!request||!Valid(q))){Say("本地未找到这首歌，发 /songs 查看曲库。");return;}
   Song song=hits.FirstOrDefault()??new Song(q,null,Sound:cmd=="/sc");
   if(queue.Count>=Limit){Say("队列已满");return;}
   queue.Enqueue(song);Prepare();
   if(playing==null)Next();else Say("排队第 "+queue.Count+" 首 · "+song.Title+(mode=="one"?"，发 /loop off 退出单曲循环。":""));
  }
 }

 sealed class Fetch {
  public Song Item;
  public string Dir;
  public CancellationTokenSource Cancel=new();
  public Task<(string file,string title)> Job;
  // Process-local replay buffer. Only retain complete tracks, at most 48 MiB.
  static readonly object cacheGate=new();
  static readonly Dictionary<Song,(DateTime until,string title,byte[] audio)> recent=new();
  static void Prune(){
   var now=DateTime.UtcNow;
   foreach(var key in recent.Where(x=>x.Value.until<=now).Select(x=>x.Key).ToArray())recent.Remove(key);
  }
  static readonly Timer sweeper=new(_=>{lock(cacheGate)Prune();},null,60000,60000);
  public bool Cached;
  async Task<(string file,string title)> Load(){
   (DateTime until,string title,byte[] audio) entry;
   lock(cacheGate){Prune();Cached=recent.TryGetValue(Item,out entry);}
   if(Cached){
    string path=Path.Combine(Dir,"replay.bin");
    await File.WriteAllBytesAsync(path,entry.audio,Cancel.Token);
    Console.WriteLine("使用内存缓存 · "+entry.title);
    return(path,entry.title);
   }
   var result=await Resolve(Item,Dir,Cancel.Token,arrival);
   try{
    if(new FileInfo(result.file).Length<=16000000){
     var audio=await File.ReadAllBytesAsync(result.file,Cancel.Token);
     lock(cacheGate){
      recent[Item]=(DateTime.UtcNow.AddMinutes(15),result.title,audio);
      while(recent.Values.Sum(x=>x.audio.Length)>48*1024*1024)recent.Remove(recent.MinBy(x=>x.Value.until).Key);
     }
    }
   }catch(IOException){}
   return result;
  }
  public void Forget(){lock(cacheGate)recent.Remove(Item);}
  readonly Arrival arrival=new();
  public async Task<(string file,string title)> Ready()=>await await Task.WhenAny(arrival.First.Task,Job);
  public Fetch(Song item){
   Item=item;
   Dir=Path.Combine(Path.GetTempPath(),"tsdj-"+Guid.NewGuid().ToString("N"));
   Job=Task.Run(async ()=>{
    Directory.CreateDirectory(Dir);
    return await Load();
   });
  }
  public void Release(){
   Cancel.Cancel();
   _=Job.ContinueWith(done=>{
    _=done.Exception;
    Cleanup(Dir);Cancel.Dispose();
   },TaskScheduler.Default);
  }
 }
 static void Cleanup(string dir){
  for(int i=0;i<6;i++){
   try{if(Directory.Exists(dir))Directory.Delete(dir,true);return;}
   catch(IOException){Thread.Sleep(150);}
   catch(UnauthorizedAccessException){Thread.Sleep(150);}
  }
  Console.WriteLine("临时文件仍被占用 "+dir);
 }
 Fetch ahead;
 bool started;
 void DropAhead(){ahead?.Release();ahead=null;}
 void Prepare(){
  if(!started||closed||playing==null||playing.IsCancellationRequested)return;
  var item=queue.FirstOrDefault();
  if(ahead!=null&&ahead.Item!=item)DropAhead();
  if(item!=null&&item.Path==null&&ahead==null)ahead=new Fetch(item);
 }
 Song active;
 void Next(Song repeat=null){
  playing?.Dispose();playing=null;current="";paused=false;started=false;
  var s=repeat;
  if(closed||(s==null&&!queue.TryDequeue(out s))){DropAhead();return;}
  active=s;
  current=s.Title;
  playing=new CancellationTokenSource();
  var token=playing.Token;
  Fetch fetch=null;
  if(ahead!=null&&ahead.Item==s){fetch=ahead;ahead=null;}
  _=Task.Run(async ()=>{
   bool completed=false;
   try{
    string file=s.Path;
    if(file==null){
     if(fetch==null||!fetch.Job.IsCompletedSuccessfully)Say("正在加载 · "+s.Title);
     fetch??=new Fetch(s);
     using var reg=token.Register(()=>fetch.Cancel.Cancel());
     var match=await fetch.Ready();
     file=match.file;
     lock(gate){token.ThrowIfCancellationRequested();current=match.title;}
    }
    while(true){
     token.ThrowIfCancellationRequested();
     StreamSong(file,token,(data,size)=>client?.SendAudio(data.AsSpan(0,size),Codec.OpusMusic),()=>{
      lock(gate){token.ThrowIfCancellationRequested();started=true;Prepare();Say("正在播放 · "+current);}
     },fetch);
     lock(gate){if(mode!="one"||closed||token.IsCancellationRequested)break;}
    }
    completed=true;
   }catch(Exception ex){if(!token.IsCancellationRequested){fetch?.Forget();Console.WriteLine(ex.Message);Say("未能播放 · "+s.Title+"，请换歌名或音源。");}}
   finally{
    fetch?.Release();
    lock(gate)Finish(s,completed&&!token.IsCancellationRequested);
   }
  });
 }

 static Process Start(string exe,params string[] args){
  var si=new ProcessStartInfo(Bin(exe)){UseShellExecute=false,RedirectStandardOutput=exe=="ffmpeg.exe",RedirectStandardInput=args.Contains("pipe:0"),CreateNoWindow=true};
  foreach(var a in args)si.ArgumentList.Add(a);
  return Process.Start(si);
 }
 static void Kill(Process p){try{if(!p.HasExited)p.Kill(true);}catch{}}
 [DllImport("libopus.dll")] static extern IntPtr opus_encoder_create(int rate,int channels,int app,out int error);
 [DllImport("libopus.dll")] static extern int opus_encode(IntPtr enc,short[] pcm,int frames,[Out]byte[] data,int max);
 [DllImport("libopus.dll")] static extern void opus_encoder_destroy(IntPtr enc);
 [DllImport("libopus.dll")] static extern int opus_encoder_ctl(IntPtr enc,int request,int value);
 [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
 [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
 void StreamSong(string file,CancellationToken token,Action<byte[],int> send,Action ready,Fetch fetch=null){
  bool stream=fetch!=null&&!fetch.Job.IsCompletedSuccessfully;
  using var p=stream?Start("ffmpeg.exe","-nostdin","-v","error","-protocol_whitelist","pipe","-probesize","32768","-analyzeduration","100000","-i","pipe:0","-vn","-ar","48000","-ac","2","-f","s16le","pipe:1"):Start("ffmpeg.exe","-nostdin","-v","error","-protocol_whitelist","file,pipe","-i",file,"-vn","-ar","48000","-ac","2","-f","s16le","pipe:1");
  using var reg=token.Register(()=>Kill(p));
  using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);
  var feed=stream?Task.Run(()=>Feed(p,file,fetch,lifetime.Token)):Task.CompletedTask;
  var encoder=opus_encoder_create(48000,2,2049,out int error);
  timeBeginPeriod(1);
  try{
   if(error!=0||opus_encoder_ctl(encoder,4002,64000)!=0)throw new Exception("Opus encoder");
   short[] pcm=new short[1920];byte[] buf=new byte[1024];
   var input=p.StandardOutput.BaseStream;
   var clock=Stopwatch.StartNew();long due=0;int count=0;
   while(true){
    token.ThrowIfCancellationRequested();
    var bytes=MemoryMarshal.AsBytes(pcm.AsSpan());
    int n=input.ReadAtLeast(bytes,bytes.Length,false);
    if(n==0)break;
    bytes.Slice(n).Clear();
    if(count++==0){ready();clock.Restart();}
    while(paused){token.ThrowIfCancellationRequested();Thread.Sleep(40);due=clock.ElapsedMilliseconds;}
    int vol=cfg.Volume;
    for(int i=0;i<pcm.Length;i++)pcm[i]=(short)(pcm[i]*vol/100);
    int size=opus_encode(encoder,pcm,960,buf,buf.Length);
    if(size<0)throw new Exception("Opus "+size);
    long delay=due-clock.ElapsedMilliseconds;
    if(delay>0)Thread.Sleep((int)delay);
    token.ThrowIfCancellationRequested();
    send(buf,size);
    due=Math.Max(due,clock.ElapsedMilliseconds-10)+20;
   }
   p.WaitForExit();
   token.ThrowIfCancellationRequested();
   if(feed.IsCompleted)feed.GetAwaiter().GetResult();
   if(count==0||p.ExitCode!=0)throw new Exception("解码失败");
  }finally{lifetime.Cancel();Kill(p);try{p.WaitForExit(2500);feed.Wait(1500);}catch{}if(encoder!=IntPtr.Zero)opus_encoder_destroy(encoder);timeEndPeriod(1);}
 }
 static string Ask(string label){Console.Write(label+" > ");return Console.ReadLine()?.Trim()??"";}
 static string Secret(string label){
  Console.Write(label+"（无则回车）> ");var s="";
  while(true){var k=Console.ReadKey(true);if(k.Key==ConsoleKey.Enter){Console.WriteLine();return s;}
   if(k.Key==ConsoleKey.Backspace&&s.Length>0)s=s[..^1];else if(!char.IsControl(k.KeyChar))s+=k.KeyChar;}
 }
 static IdentityData Identity(bool test){
  string path="identity.key";
  string[] lines;
  if(test||!File.Exists(path)){
   var id=TsCrypt.GenerateNewIdentity(10);
   lines=new[]{id.PrivateKeyString,id.ValidKeyOffset.ToString()};
   if(!test)File.WriteAllLines(path,lines);
   if(TsCrypt.LoadIdentity(lines[0],id.ValidKeyOffset).Value.ClientUid!=id.ClientUid)throw new Exception("身份校验失败");
  }else lines=File.ReadAllLines(path);
  return TsCrypt.LoadIdentity(lines[0],ulong.Parse(lines[1])).Value;
 }
 async Task<bool> Run(ConnectionDataFull data,DedicatedTaskScheduler sch){
  scheduler=sch;
  Scan();
  using var c=new TsFullClient(sch);client=c;
  var end=new TaskCompletionSource<Reason>(TaskCreationOptions.RunContinuationsAsynchronously);
  c.OnDisconnected+=(_,e)=>{lock(gate){closed=true;queue.Clear();DropAhead();loading?.Cancel();playing?.Cancel();}Console.WriteLine("连接结束 "+e.ExitReason+" "+e.Error);end.TrySetResult(e.ExitReason);};
  c.OnErrorEvent+=(_,e)=>Console.WriteLine(e);
  c.OnEachTextMessage+=(_,e)=>{
   if(e.Target!=TextMessageTargetMode.Channel||e.InvokerId.Equals(c.ClientId))return;
   try{
     var uid=e.InvokerUid?.Value;
     if(string.IsNullOrWhiteSpace(uid)&&c.Book.Clients.TryGetValue(e.InvokerId,out var who))uid=who.Uid?.Value;
     if(string.IsNullOrWhiteSpace(uid))Console.WriteLine("未识别身份，按普通听众处理。");
     if(e.Message.Trim()=="试音")Console.WriteLine("已收到频道试音请求");
     Message(uid,e.Message);
    }catch(Exception ex){Console.WriteLine(ex.Message);}
  };
  Console.WriteLine("正在连接 "+cfg.Server+" · 曲库 "+songs.Length+" 首");
  var joining=c.Connect(data);
  if(await Task.WhenAny(joining,end.Task,Task.Delay(35000))!=joining){Console.WriteLine("未能连接，请检查语音端口、网络和密码。");return false;}
  var result=await joining;
  if(!result.Ok){Console.WriteLine("无法加入 "+result.Error);return false;}
  Console.WriteLine("已连接，请在 TS3 确认机器人所在频道。");
  if(cfg.PublicRequests)Console.WriteLine("全员点歌已开启，无需绑定。请在同频道发送 /help 查看指令");
  if(cfg.Owner=="")Console.WriteLine("仅管理操作需要绑定，管理员可发送 绑定 "+pin);
  else Console.WriteLine("已经绑定。在频道里发送 试音 或 /help");
  var reason=await end.Task;
  return reason==Reason.Timeout||reason==Reason.ServerShutdown;
 }
 static async Task<int> Main(string[] args){
  Console.OutputEncoding=Encoding.UTF8;Console.InputEncoding=Encoding.UTF8;
  try{
   if(args.Contains("--timing"))return await Timing(args.Last());
   if(args.Contains("--probe"))return await Probe();
   bool test=args.Contains("--test");
   if(test){
    var d=new DJ();d.Scan();
    if(d.Search("试音",true).Length!=1||d.Search("试",false).Length<1||d.Search("闲聊",true).Length!=0)throw new Exception("匹配失败");
    Identity(true);
    if(HelpPages.Any(p=>p.Length>240||Encoding.UTF8.GetByteCount(p)>800))throw new Exception("帮助菜单超长");
    d.Message("a","/help");if(d.nextHelp==default)throw new Exception("帮助未触发");d.Message("a","music：试音");if(d.playing!=null)throw new Exception("旧命令未删除");
    var sample=d.songs.First(x=>x.Title=="试音");
    d.songs=new[]{new Song("周杰伦 - 示例一",sample.Path),new Song("周杰伦 - 示例二",sample.Path),sample};
    d.IndexLists();d.lastScan=DateTime.UtcNow;
    d.Message("a","/list 周杰伦歌单");d.Message("b","/p 试音");d.Message("b","/pause");
    if(!d.paused||d.queue.Count!=2||d.current!="周杰伦 - 示例一")throw new Exception("歌单失败");
    d.Message("b","/resume");d.Message("b","/loop one");d.Message("a","/next");
    await Task.Delay(500);
    if(d.current!="周杰伦 - 示例二"||d.mode!="off")throw new Exception("切歌失败");
    d.Message("b","/loop all");d.Message("a","/next");await Task.Delay(500);
    if(d.current!="试音"||d.queue.Count!=1||d.queue.Peek().Title!="周杰伦 - 示例二")throw new Exception("列表循环失败");
    d.Message("b","/loop off");d.Message("b","/stop");
    if(d.playing==null||d.playing.IsCancellationRequested)throw new Exception("管理权限错误");
    cfg.Owner="admin";d.Message("admin","/stop");await Task.Delay(400);
    if(d.queue.Count!=0||d.playing!=null)throw new Exception("停止错误");
    Console.WriteLine("命令、歌单、切歌、列表循环、权限通过");
    var folderTest=new DJ();
    folderTest.songs=new[]{new Song("示例",Path.GetFullPath(Path.Combine(cfg.Folder,"夜晚","示例.mp3")))};
    folderTest.IndexLists();if(folderTest.lists["夜晚"].Count!=1)throw new Exception("文件夹歌单错误");
    lock(d.gate){
     d.mode="one";d.queue.Enqueue(sample);d.Finish(d.songs[0],true);
     if(d.current!=d.songs[0].Title||d.queue.Count!=1)throw new Exception("单曲循环错误");
     d.Message("admin","/stop");
    }
    await Task.Delay(400);
    lock(d.gate){
     d.mode="all";d.queue.Enqueue(sample);d.Finish(d.songs[1],true);
     if(d.current!="试音"||d.queue.Peek()!=d.songs[1])throw new Exception("列表回放错误");
     d.Message("admin","/stop");
    }
    await Task.Delay(400);
    Console.WriteLine("文件夹歌单和正常播完后的两种循环逻辑通过");
    using var sc=new DedicatedTaskScheduler(new TSLib.Helper.Id(1));
    await sc.Invoke(()=>{using var client=new TsFullClient(sc);});
    int n=0;var sw=Stopwatch.StartNew();
    d.StreamSong("Music/试音.flac",CancellationToken.None,(b,l)=>{if(l>0)n++;},()=>{});
    Console.WriteLine($"身份、客户端、曲库通过。Opus {n} 帧，耗时 {sw.Elapsed.TotalSeconds:F2} 秒");
    return n==400?0:1;
   }
   if(File.Exists("settings.json"))cfg=JsonSerializer.Deserialize<Settings>(File.ReadAllText("settings.json"));
   if(cfg.Server==""||args.Contains("--setup")){
    cfg.Server=Ask("TS3 服务器地址（域名或 IP，可带语音端口）");
    if(cfg.Server=="")return 0;
    cfg.Channel=Ask("频道路径（如 /游戏/听歌，回车进默认频道）");
    cfg.AskPasswords=Ask("需要服务器或频道密码吗？需要请输入 y").ToLowerInvariant()=="y";
    cfg.Owner="";cfg.Save();
   }
   string sp=cfg.AskPasswords?Secret("服务器密码"):"",cp=cfg.AskPasswords?Secret("频道密码"):"";
   var data=new ConnectionDataFull(cfg.Server,Identity(false),TsVersionSigned.VER_WIN_3_5_3,cfg.Name,Password.FromPlain(sp),cfg.Channel,Password.FromPlain(cp));
   using var sch=new DedicatedTaskScheduler(new TSLib.Helper.Id(1));
   while(await sch.InvokeAsync(()=>new DJ().Run(data,sch))){
    Console.WriteLine("15 秒后尝试重连");await Task.Delay(15000);
   }
   return 0;
  }catch(Exception ex){Console.WriteLine(ex.ToString());return 1;}
 }
}










