建立指令
ollama create {name} -f Modelfile

 ModelFile:
 FROM ./Qwen3.5-2B-Q4_K_M.gguf

TEMPLATE """{{- if .System }}<|im_start|>system
{{ .System }}<|im_end|>
{{ end }}{{- if .Tools }}<|im_start|>system
# Tools

You may call one or more functions to assist with the user query.

Available tools:
{{- range .Tools }}
{{- . | json }}
{{- end }}<|im_end|>
{{ end }}{{- range .Messages }}{{- if eq .Role "tool" }}<|im_start|>user
<tool_response>
{{ .Content }}
</tool_response><|im_end|>
{{- else }}<|im_start|>{{ .Role }}
{{- if .ToolCalls }}
{{- range .ToolCalls }}
<tool_call>
{{- . | json }}
</tool_call>
{{- end }}
{{- else }} {{ .Content }}{{- end }}<|im_end|>
{{- end }}
{{ end }}<|im_start|>assistant
"""

PARAMETER stop "<|im_start|>"
PARAMETER stop "<|im_end|>"
PARAMETER temperature 1.0
PARAMETER top_p 1.0
PARAMETER top_k 20
PARAMETER num_ctx 2048
PARAMETER num_predict 512
