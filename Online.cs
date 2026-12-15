using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

partial class DJ {
 sealed class Arrival {
  public readonly TaskCompletionSource<(string file,string title)> First=new(TaskCreationOptions.RunContinuationsAsynchronously);
  public bool Begun=>First.Task.IsCompletedSuccessfully;
  public async Task Copy(Stream input,string path,string title,CancellationToken ct){
   await using var output=new FileStream(path,FileMode.Create,FileAccess.Write,FileShare.Read,8192,true);
   byte[] buf=new byte[32768];int n;
   while((n=await input.ReadAsync(buf,ct))!=0){
    if(output.Position+n>60000000)throw new Exception("音频超过 60 MB");
    await output.WriteAsync(buf.AsMemory(0,n),ct);
    if(!Begun&&output.Position>=32768){
     await output.FlushAsync(ct);
     First.TrySetResult((path,title));
    }
   }
   if(output.Position<32768)throw new Exception("没有收到有效音频");
  }
 }
 static async Task<(string file,string title)> LiveVideo(Song s,string dir,string url,Arrival arrival,CancellationToken ct){
  using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
  limit.CancelAfter(TimeSpan.FromSeconds(s.Sound?100:80));
  var meta=Path.Combine(dir,"name.json");
  var path=Path.Combine(dir,"video.bin");
  var si=new ProcessStartInfo(Bin("yt-dlp.exe")){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true,StandardErrorEncoding=Encoding.UTF8};
  var args=new List<string>{"--ignore-config","--encoding","utf-8","--no-progress","--no-cache-dir","--no-playlist","--socket-timeout","6","--retries","1","--extractor-retries","0","--ffmpeg-location",Bin("ffmpeg.exe"),"--concurrent-fragments","4","--max-filesize","60M","--match-filter","duration >= 30 & duration <= 900 & !is_live","--no-simulate","--print-to-file","before_dl:%(title)j",meta};
  if(!s.Sound)args.AddRange(new[]{"--extractor-args","youtube:skip=hls,dash,translated_subs"});
  args.AddRange(new[]{"-f",s.Sound?"bestaudio/best":"bestaudio[ext=webm]/bestaudio/best","-o","-","--",url});
  foreach(var arg in args)si.ArgumentList.Add(arg);
  using var p=Process.Start(si);
  using var reg=limit.Token.Register(()=>Kill(p));
  var err=p.StandardError.ReadToEndAsync();
  try{
   while(!File.Exists(meta)&&!p.HasExited)await Task.Delay(30,limit.Token);
   string name=s.Title;
   try{name=JsonSerializer.Deserialize<string>(File.ReadAllLines(meta).Last());}catch{}
   var title=(s.Sound?"SoundCloud · ":"YouTube · ")+Brief(Clean(name));
   await arrival.Copy(p.StandardOutput.BaseStream,path,title,limit.Token);
   await p.WaitForExitAsync(limit.Token);
   if(p.ExitCode!=0)throw new IOException("音频传输中断");
   return(path,title);
  }finally{
   Kill(p);try{p.WaitForExit(1500);}catch{}
   if(err.IsCompletedSuccessfully&&err.Result.Contains("ERROR:"))Console.WriteLine(Brief(err.Result.Split("ERROR:").Last()));
  }
 }
 static async Task Feed(Process p,string file,Fetch f,CancellationToken ct){
  using var output=p.StandardInput.BaseStream;
  using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,32768,true);
  byte[] buffer=new byte[32768];
  while(true){
   bool done=f.Job.IsCompleted;
   int n=await input.ReadAsync(buffer,ct);
   if(n>0){await output.WriteAsync(buffer.AsMemory(0,n),ct);continue;}
   if(done){await f.Job;return;}
   await Task.Delay(25,ct);
  }
 }
 static async Task<int> Timing(string type){
  Song song=type=="cloud"?new Song("网易云测试",null,null,2163210456):type=="sc"?new Song("周杰伦 晴天",null,Sound:true):new Song("晴天",null);
  var sw=Stopwatch.StartNew();
  var f=new Fetch(song);
  using var cts=new CancellationTokenSource();
  try{
   var match=await f.Ready();
   Console.WriteLine($"{match.title} 缓冲就绪 {sw.Elapsed.TotalSeconds:F2}s");
   int frames=0;
   try{
    new DJ().StreamSong(match.file,cts.Token,(b,n)=>{
     if(++frames==1)Console.WriteLine($"首帧 {sw.Elapsed.TotalSeconds:F2}s，下载完成={f.Job.IsCompleted}");
     if(frames==150)cts.Cancel();
    },()=>{},f);
   }catch(OperationCanceledException)when(cts.IsCancellationRequested){}
   Console.WriteLine($"帧数 {frames} 耗时 {sw.Elapsed.TotalSeconds:F2}s");
   await f.Job;
   Console.WriteLine($"完整下载 {sw.Elapsed.TotalSeconds:F2}s");
   var replayWatch=Stopwatch.StartNew();
   var replay=new Fetch(song);
   using var stop=new CancellationTokenSource();
   try{
    var saved=await replay.Ready();
    if(!replay.Cached)throw new Exception("缓存未命中");
    try{new DJ().StreamSong(saved.file,stop.Token,(b,n)=>{Console.WriteLine($"再次点歌首帧 {replayWatch.Elapsed.TotalSeconds:F3}s");stop.Cancel();},()=>{},replay);}
    catch(OperationCanceledException)when(stop.IsCancellationRequested){}
    if(!stop.IsCancellationRequested)throw new Exception("缓存无音频");
   }finally{replay.Release();}
   return frames==150?0:1;
  }finally{f.Release();try{await f.Job;}catch{}await Task.Delay(500);}
 }

 static readonly HttpClient web=new(new HttpClientHandler{AllowAutoRedirect=false,AutomaticDecompression=System.Net.DecompressionMethods.All}){Timeout=TimeSpan.FromSeconds(12)};
 static string Clean(string text)=>Regex.Replace(text,@"[\p{C}\[\]]"," ").Trim();
 static string Brief(string s)=>s.Length>100?s[..100]:s;
 static bool Valid(string q)=>q.Length is >0 and <=100&&Key(q)!=""&&!Regex.IsMatch(q,@"(?i)://|www\.|[\p{C}]");
 static async Task<string> Yt(string[] args,int seconds,CancellationToken ct){
  using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
  limit.CancelAfter(TimeSpan.FromSeconds(seconds));
  var si=new ProcessStartInfo(Bin("yt-dlp.exe")){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
  foreach(string a in new[]{"--ignore-config","--encoding","utf-8","--no-progress","--no-cache-dir","--no-playlist","--socket-timeout","7","--retries","1","--extractor-retries","0"}.Concat(args))si.ArgumentList.Add(a);
  using var p=Process.Start(si);
  using var reg=limit.Token.Register(()=>Kill(p));
  var stderr=p.StandardError.ReadToEndAsync();
  var stdout=p.StandardOutput.ReadToEndAsync();
  await p.WaitForExitAsync();
  string output=await stdout,err=await stderr;
  ct.ThrowIfCancellationRequested();
  if(limit.IsCancellationRequested)throw new TimeoutException("YouTube 超时");
  if(p.ExitCode!=0||string.IsNullOrWhiteSpace(output))throw new Exception("YouTube 未返回可用结果 "+Brief(err.Split('\n').LastOrDefault(l=>l.StartsWith("ERROR"))??""));
  return output.Trim();
 }
 static async Task<List<Song>> Mix(string query,CancellationToken ct){
  var result=new List<Song>();
  var data=await Yt(new[]{"--flat-playlist","--dump-json","--","ytsearch20:"+query+" 官方 MV"},18,ct);
  foreach(var line in data.Split('\n',StringSplitOptions.RemoveEmptyEntries)){
   using var doc=JsonDocument.Parse(line);
   var row=doc.RootElement;
   string id=row.GetProperty("id").GetString(),title=Clean(row.GetProperty("title").GetString());
   if(!Regex.IsMatch(id,@"^[A-Za-z0-9_-]{11}$")||!row.TryGetProperty("duration",out var time)||time.ValueKind!=JsonValueKind.Number||time.GetDouble() is <60 or >900||result.Any(t=>t.Video==id)||Regex.IsMatch(title,@"翻唱|串烧|串燒|合集|伴奏|cover\b",RegexOptions.IgnoreCase))continue;
   result.Add(new Song(Brief(title),null,id));
   if(result.Count==12)break;
  }
  if(result.Count==0)throw new Exception("没有合适的短曲");
  return result;
 }
 static async Task<JsonElement> Api(string route,CancellationToken ct){
  using var r=await web.GetAsync("https://music.163.com/api/"+route,ct);
  r.EnsureSuccessStatusCode();
  using var doc=JsonDocument.Parse(await r.Content.ReadAsByteArrayAsync(ct));
  return doc.RootElement.GetProperty("result").Clone();
 }
 static Song Track(JsonElement t){
  var title=Clean(t.GetProperty("name").GetString());
  var artists=string.Join("、",t.GetProperty("artists").EnumerateArray().Select(a=>a.GetProperty("name").GetString()));
  return new Song(Brief(Clean(artists)+" - "+title),null,null,t.GetProperty("id").GetInt64());
 }
 static bool Allowed(JsonElement t){
  if(t.TryGetProperty("fee",out var fee)&&fee.ValueKind==JsonValueKind.Number&&fee.GetInt32() is 1 or 4)return false;
  return !t.TryGetProperty("duration",out var d)||d.ValueKind!=JsonValueKind.Number||d.GetDouble() is >=30000 and <=900000;
 }
 static async Task<(string,List<Song>)> CloudList(string name,CancellationToken ct){
  string id=name;
  if(!Regex.IsMatch(id,@"^[0-9]{1,16}$")){
   var search=await Api("search/get/web?type=1000&limit=3&offset=0&s="+Uri.EscapeDataString(name),ct);
   id=search.GetProperty("playlists")[0].GetProperty("id").GetInt64().ToString();
  }
  var list=await Api("playlist/detail?id="+id,ct);
  var tracks=list.GetProperty("tracks").EnumerateArray().Where(Allowed).Select(Track).DistinctBy(x=>x.Cloud).Take(20).ToList();
  if(tracks.Count==0)throw new Exception("没有可尝试的公开曲目");
  return ("网易云 · "+Brief(Clean(list.GetProperty("name").GetString())),tracks);
 }
 static async Task<string> CloudFile(long id,string dir,CancellationToken ct,Arrival arrival,string title){
  using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
  deadline.CancelAfter(TimeSpan.FromSeconds(22));
  var token=deadline.Token;
  var url=new Uri($"https://music.163.com/song/media/outer/url?id={id}.mp3");
  for(int i=0;i<4;i++){
   using var r=await web.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,token);
   if((int)r.StatusCode is >=300 and <400 && r.Headers.Location!=null){
    var dest=new Uri(url,r.Headers.Location);
    if(!new[]{".music.126.net",".music.163.com",".music.163.net"}.Any(s=>dest.Host.EndsWith(s,StringComparison.OrdinalIgnoreCase))||!dest.IsDefaultPort||dest.UserInfo!="")throw new Exception("非音乐 CDN");
    url=new UriBuilder(dest){Scheme="https",Port=-1}.Uri;continue;
   }
   r.EnsureSuccessStatusCode();
   if(r.Content.Headers.ContentType?.MediaType?.StartsWith("audio/")!=true||r.Content.Headers.ContentLength>60000000)throw new Exception("未提供完整音频");
   string file=Path.Combine(dir,"cloud.mp3");
   await using var input=await r.Content.ReadAsStreamAsync(token);
   if(arrival!=null){await arrival.Copy(input,file,title,token);return file;}
   await using var output=File.Create(file);
   byte[] buf=new byte[65536];int n;
   while((n=await input.ReadAsync(buf,token))!=0){
    if(output.Length+n>60000000)throw new Exception("文件超出限制");
    await output.WriteAsync(buf.AsMemory(0,n),token);
   }
   if(output.Length<150000)throw new Exception("音频过短");
   return file;
  }
  throw new Exception("重定向过多");
 }
 static async Task<(string file,string title)> Resolve(Song s,string dir,CancellationToken ct,Arrival arrival=null){
  if(s.Cloud>0)return(await CloudFile(s.Cloud,dir,ct,arrival,"网易云 · "+s.Title),"网易云 · "+s.Title);
  try{
   var url=s.Sound?"scsearch1:"+s.Title:s.Video!=null?"https://www.youtube.com/watch?v="+s.Video:"ytsearch1:"+s.Title+" 官方 MV";
   if(arrival!=null)return await LiveVideo(s,dir,url,arrival,ct);
   string info=await Yt(new[]{"--ffmpeg-location",Bin("ffmpeg.exe"),"--concurrent-fragments","4","--max-filesize","60M","--match-filter","duration >= 30 & duration <= 900 & !is_live","-f","bestaudio/best","--print","after_move:%(title)j","-o",Path.Combine(dir,"track.%(ext)s"),"--",url},s.Sound?80:55,ct);
   var path=Directory.GetFiles(dir,"track.*").First(f=>!f.EndsWith(".part")&&new FileInfo(f).Length>10000);
   return(path,(s.Sound?"SoundCloud · ":"YouTube · ")+Brief(Clean(JsonSerializer.Deserialize<string>(info.Split('\n').Last()))));
  }catch(Exception e)when(!ct.IsCancellationRequested&&arrival?.Begun!=true&&s.Video==null&&!s.Sound){
   Console.WriteLine(e.Message+"，尝试网易云公开音频");
  }
  try{
  var data=await Api("search/get/web?type=1&limit=12&offset=0&s="+Uri.EscapeDataString(s.Title),ct);
  var candidates=data.GetProperty("songs").EnumerateArray().Where(Allowed).Select(Track)
    .Where(t=>s.Title.Split(' ',StringSplitOptions.RemoveEmptyEntries).All(k=>Key(t.Title).Contains(Key(k))))
    .OrderByDescending(t=>Key(t.Title.Split(" - ").Last())==Key(s.Title)).Take(2);
  foreach(var t in candidates){
   try{return(await CloudFile(t.Cloud,dir,ct,arrival,"网易云 · "+t.Title),"网易云 · "+t.Title);}
   catch(Exception ex)when(!ct.IsCancellationRequested&&arrival?.Begun!=true){Console.WriteLine(ex.Message);}
  }
  }catch(Exception ex)when(!ct.IsCancellationRequested&&arrival?.Begun!=true){Console.WriteLine(ex.Message);}
  ct.ThrowIfCancellationRequested();
  Console.WriteLine("尝试 SoundCloud");
  return await Resolve(s with {Sound=true},dir,ct,arrival);
 }
 CancellationTokenSource loading;
 DateTime nextList;
 void LoadList(string name,bool cloud){
  if(!online){Say("在线功能已关闭。");return;}
  name=Regex.Replace(name,@"歌单$","").Trim();
  if(!Valid(name)){Say("请发 /list 周杰伦 或 /wy 网易云歌单ID");return;}
  if(loading!=null||DateTime.UtcNow<nextList){Say("歌单正在加载或刚刚点过，请稍后再试。");return;}
  nextList=DateTime.UtcNow.AddSeconds(10);
  loading=new CancellationTokenSource();var token=loading.Token;
  Say("正在查找在线歌单 · "+name);
  _=Task.Run(async ()=>{
   try{
    string label="YouTube 合集 · "+name;
    List<Song> set;
    if(cloud||Regex.IsMatch(name,@"^[0-9]{4,16}$"))(label,set)=await CloudList(name,token);
    else try{set=await Mix(name,token);}
    catch(Exception e)when(!token.IsCancellationRequested){Console.WriteLine(e.Message);(label,set)=await CloudList(name,token);}
    lock(gate){
     if(token.IsCancellationRequested||closed)return;
     int count=Math.Min(set.Count,Math.Max(0,Limit-queue.Count));
     foreach(var item in set.Take(count))queue.Enqueue(item);
     Say(label+" · 已加入 "+count+" 首，发 /q 查看队列");
     if(playing==null)Next();else Prepare();
    }
   }catch(Exception ex){if(!token.IsCancellationRequested){Console.WriteLine(ex.Message);Say("在线歌单不可用，请换关键词或公开歌单 ID。");}}
   finally{lock(gate){loading.Dispose();loading=null;}}
  });
 }

 static async Task<int> Probe(){
  var dir=Directory.CreateTempSubdirectory("tsdj-check-").FullName;
  try{
   var token=CancellationToken.None;
   var mix=Mix("周杰伦",token);
   var single=Resolve(new Song("晴天",null),dir,token);
   var sub=Directory.CreateDirectory(Path.Combine(dir,"sc")).FullName;
   var sc=Resolve(new Song("周杰伦 晴天",null,Sound:true),sub,token);
   var named=await CloudList("3778678",token);
   Console.WriteLine(named.Item1+" "+named.Item2.Count);
   var cloud=await Resolve(named.Item2[0],dir,token);
   Console.WriteLine(cloud.title+" "+new FileInfo(cloud.file).Length);
   var songs=await mix;Console.WriteLine("合集 "+songs.Count+" "+songs[0].Title);
   var result=await single;
   Console.WriteLine(result.title+" "+new FileInfo(result.file).Length);
   var alt=await sc;
   Console.WriteLine(alt.title+" "+new FileInfo(alt.file).Length);
   foreach(var f in new[]{cloud.file,result.file,alt.file}){
    using var stop=new CancellationTokenSource();
    int count=0;
    try{new DJ().StreamSong(f,stop.Token,(b,n)=>{if(++count==50)stop.Cancel();},()=>{});}
    catch(OperationCanceledException){}
    if(count!=50)throw new Exception("解码失败");
    Console.WriteLine("Opus "+count+" 帧");
   }
   return 0;
  }finally{Cleanup(dir);}
 }
}



