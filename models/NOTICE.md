# Model notice: potion-base-8M

`potion-base-8M.omlv` is the model of oml's semantic (hybrid) search. It ships next to `oml.exe` and is read from disk; oml
never downloads it. It is used only when `search.semantic` is on (see `docs/oml-config.example.jsonc`).

| | |
|---|---|
| Model | `potion-base-8M` (Model2Vec static embeddings, 256 dimensions) |
| Source | https://huggingface.co/minishlab/potion-base-8M, by MinishLab (Stephan Tulkens, Thomas van Dongen) |
| License | MIT (the model card states `license: mit`) |
| File | `potion-base-8M.omlv`, 8,015,155 bytes |
| SHA-256 | `19c16d01739c7ec648feb1133bc5c9cbbdebdd8621e0fedad05deacfba35f9d1` |

## How the file was made

The Hugging Face files of the model (`tokenizer.json`, `model.safetensors`, `config.json`) were converted with the
`export-model` command of the author's OmlSearch (`Model2VecEmbedder.ExportOmlv`): the embedding matrix is quantized to 8 bits
with one scale per row, and the tokenizer is stored in the same binary file. The weights are the model's own; nothing was
trained or changed.

## License

The model card states `license: mit` and the model repository has no LICENSE file of its own (checked 2026-12-05:
https://huggingface.co/minishlab/potion-base-8M/tree/main). The MIT text below carries the copyright line of the authors'
Model2Vec LICENSE (https://github.com/MinishLab/model2vec/blob/main/LICENSE), the license file the authors publish.

```
MIT License

Copyright (c) 2024 Thomas van Dongen

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

Citation given on the model card: Stephan Tulkens and Thomas van Dongen, "Model2Vec: Fast State-of-the-Art Static
Embeddings", 2024, https://doi.org/10.5281/zenodo.17270888.
