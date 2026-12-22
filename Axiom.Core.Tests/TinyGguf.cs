using System.Text;

namespace Axiom.Core.Tests;

/// <summary>
/// Writes a GGUF of about 1 MB that llama.cpp loads as a real llama model and that always answers with fixed text:
/// all attention and feed-forward weights are zero, so each token only decides the next one. Good for load, stream
/// and unload plumbing without downloading a model. It says nothing about answer quality or speed.
/// </summary>
internal static class TinyGguf
{
    private const string Start = "<|im_start|>", End = "<|im_end|>";
    private const int Width = 320, Heads = 4, FeedForward = 8;

    public static readonly string[] Answer = ["Hello", " from", " the", " tiny", " local", " model", "."];

    /// <param name="reply">The pieces of the reply, in order. With <paramref name="endless"/> they repeat until stopped.</param>
    public static void Write(string path, string[]? reply = null, bool endless = false, int contextLength = 8192)
    {
        reply ??= Answer;
        var tokens = new List<string>();
        var types = new List<int>();
        void Add(string text, int type)
        {
            if (tokens.Contains(text)) return;
            tokens.Add(text);
            types.Add(type);
        }
        foreach (char c in ByteAlphabet()) Add(c.ToString(), 1);
        Add("ĠĠ", 1); // the one merge a BPE tokenizer must have
        Add(Start, 3);
        Add(End, 3);
        foreach (var piece in reply) Add(piece, 4);
        if (tokens.Count > Width) throw new ArgumentException("Too many reply pieces.");
        while (tokens.Count < Width) Add($"<pad{tokens.Count}>", 4);

        // The prompt ends with the newline after "assistant"; in byte-level tokens that is "Ċ".
        var chain = new List<int> { tokens.IndexOf("Ċ") };
        chain.AddRange(reply.Select(piece => tokens.IndexOf(piece)));
        var next = new int[Width];
        Array.Fill(next, tokens.IndexOf(End));
        for (int i = 0; i + 1 < chain.Count; i++) next[chain[i]] = chain[i + 1];
        if (endless) next[chain[^1]] = chain[1];

        var meta = new List<(string Key, object Value)>
        {
            ("general.architecture", "llama"),
            ("general.name", "tiny test model"),
            ("llama.context_length", (uint)contextLength),
            ("llama.embedding_length", (uint)Width),
            ("llama.block_count", 1u),
            ("llama.feed_forward_length", (uint)FeedForward),
            ("llama.attention.head_count", (uint)Heads),
            ("llama.attention.head_count_kv", (uint)Heads),
            ("llama.attention.layer_norm_rms_epsilon", 1e-5f),
            ("llama.rope.dimension_count", (uint)(Width / Heads)),
            ("tokenizer.ggml.model", "gpt2"),
            ("tokenizer.ggml.pre", "gpt-2"),
            ("tokenizer.ggml.tokens", tokens.ToArray()),
            ("tokenizer.ggml.token_type", types.ToArray()),
            ("tokenizer.ggml.merges", new[] { "Ġ Ġ" }),
            ("tokenizer.ggml.bos_token_id", (uint)tokens.IndexOf(Start)),
            ("tokenizer.ggml.eos_token_id", (uint)tokens.IndexOf(End)),
            ("tokenizer.ggml.add_bos_token", false),
            ("tokenizer.chat_template",
                "{% for message in messages %}{{'<|im_start|>' + message['role'] + '\n' + message['content'] + '<|im_end|>' + '\n'}}{% endfor %}{% if add_generation_prompt %}{{'<|im_start|>assistant\n'}}{% endif %}")
        };

        var identity = new float[Width * Width];
        var output = new float[Width * Width]; // row = token that may come next, column = current token
        for (int t = 0; t < Width; t++)
        {
            identity[t * Width + t] = 1;
            output[next[t] * Width + t] = 10;
        }
        float[] Ones() => Enumerable.Repeat(1f, Width).ToArray();
        var tensors = new List<(string Name, int[] Shape, float[] Data)>
        {
            ("token_embd.weight", [Width, Width], identity),
            ("blk.0.attn_norm.weight", [Width], Ones()),
            ("blk.0.attn_q.weight", [Width, Width], new float[Width * Width]),
            ("blk.0.attn_k.weight", [Width, Width], new float[Width * Width]),
            ("blk.0.attn_v.weight", [Width, Width], new float[Width * Width]),
            ("blk.0.attn_output.weight", [Width, Width], new float[Width * Width]),
            ("blk.0.ffn_norm.weight", [Width], Ones()),
            ("blk.0.ffn_gate.weight", [Width, FeedForward], new float[Width * FeedForward]),
            ("blk.0.ffn_up.weight", [Width, FeedForward], new float[Width * FeedForward]),
            ("blk.0.ffn_down.weight", [FeedForward, Width], new float[Width * FeedForward]),
            ("output_norm.weight", [Width], Ones()),
            ("output.weight", [Width, Width], output)
        };
        Save(path, meta, tensors);
    }

    /// <summary>
    /// A vision projector (mmproj) for the models above, small enough to run in a test: a LLaVA encoder of two blocks
    /// that turns a picture into four tokens. What it "sees" means nothing; that pictures go through mtmd is the point.
    /// </summary>
    public static void WriteProjector(string path, int textWidth = Width)
    {
        const int Image = 28, Patch = 14, Hidden = 8, Wide = 16, Blocks = 2, Positions = 1 + Image / Patch * (Image / Patch);
        var meta = new List<(string Key, object Value)>
        {
            ("general.architecture", "clip"),
            ("clip.has_vision_encoder", true),
            ("clip.projector_type", "mlp"),
            ("clip.vision.projector_type", "mlp"),
            ("clip.use_gelu", false),
            ("clip.vision.image_size", (uint)Image),
            ("clip.vision.patch_size", (uint)Patch),
            ("clip.vision.embedding_length", (uint)Hidden),
            ("clip.vision.feed_forward_length", (uint)Wide),
            ("clip.vision.projection_dim", (uint)textWidth),
            ("clip.vision.block_count", (uint)Blocks),
            ("clip.vision.attention.head_count", 2u),
            ("clip.vision.attention.layer_norm_epsilon", 1e-5f),
            ("clip.vision.image_mean", new[] { 0.5f, 0.5f, 0.5f }),
            ("clip.vision.image_std", new[] { 0.5f, 0.5f, 0.5f }),
        };
        var tensors = new List<(string Name, int[] Shape, float[] Data)>();
        float[] Fill(int count, float value) => Enumerable.Repeat(value, count).ToArray();
        void Linear(string name, int from, int to)
        {
            tensors.Add((name + ".weight", [from, to], Fill(from * to, 0.01f)));
            tensors.Add((name + ".bias", [to], new float[to]));
        }
        void Norm(string name)
        {
            tensors.Add((name + ".weight", [Hidden], Fill(Hidden, 1)));
            tensors.Add((name + ".bias", [Hidden], new float[Hidden]));
        }
        tensors.Add(("v.patch_embd.weight", [Patch, Patch, 3, Hidden], Fill(Patch * Patch * 3 * Hidden, 0.001f)));
        tensors.Add(("v.class_embd", [Hidden], new float[Hidden]));
        tensors.Add(("v.position_embd.weight", [Hidden, Positions], new float[Hidden * Positions]));
        Norm("v.pre_ln");
        for (int block = 0; block < Blocks; block++)
        {
            string at = $"v.blk.{block}.";
            Norm(at + "ln1");
            foreach (string part in new[] { "attn_q", "attn_k", "attn_v", "attn_out" })
                Linear(at + part, Hidden, Hidden);
            Norm(at + "ln2");
            Linear(at + "ffn_up", Hidden, Wide);
            Linear(at + "ffn_down", Wide, Hidden);
        }
        Linear("mm.0", Hidden, textWidth);
        Linear("mm.2", textWidth, textWidth);
        Save(path, meta, tensors);
    }

    private static void Save(string path, List<(string Key, object Value)> meta, List<(string Name, int[] Shape, float[] Data)> tensors)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("GGUF"u8);
        writer.Write(3u);
        writer.Write((ulong)tensors.Count);
        writer.Write((ulong)meta.Count);
        void Text(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            writer.Write((ulong)bytes.Length);
            writer.Write(bytes);
        }
        foreach (var (key, value) in meta)
        {
            Text(key);
            switch (value)
            {
                case uint u: writer.Write(4u); writer.Write(u); break;
                case float f: writer.Write(6u); writer.Write(f); break;
                case bool b: writer.Write(7u); writer.Write(b); break;
                case string s: writer.Write(8u); Text(s); break;
                case float[] a:
                    writer.Write(9u); writer.Write(6u); writer.Write((ulong)a.Length);
                    foreach (var item in a) writer.Write(item);
                    break;
                case string[] a:
                    writer.Write(9u); writer.Write(8u); writer.Write((ulong)a.Length);
                    foreach (var item in a) Text(item);
                    break;
                case int[] a:
                    writer.Write(9u); writer.Write(5u); writer.Write((ulong)a.Length);
                    foreach (var item in a) writer.Write(item);
                    break;
            }
        }
        ulong offset = 0;
        foreach (var (name, shape, data) in tensors)
        {
            Text(name);
            writer.Write((uint)shape.Length);
            foreach (int size in shape) writer.Write((ulong)size);
            writer.Write(0u); // F32
            writer.Write(offset);
            offset += (ulong)(data.Length * sizeof(float) + 31) / 32 * 32;
        }
        void Pad()
        {
            while (writer.BaseStream.Position % 32 != 0) writer.Write((byte)0);
        }
        Pad();
        foreach (var tensor in tensors)
        {
            writer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(tensor.Data.AsSpan()));
            Pad();
        }
    }

    /// <summary>GPT-2's printable stand-ins for the 256 byte values.</summary>
    private static IEnumerable<char> ByteAlphabet()
    {
        int extra = 0;
        for (int b = 0; b < 256; b++)
            yield return b is >= 33 and <= 126 or >= 161 and <= 172 or >= 174 ? (char)b : (char)(256 + extra++);
    }
}
