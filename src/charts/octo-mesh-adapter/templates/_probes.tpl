{{/*
A probe built only from typed fields: one handler, httpGet (path, port, scheme) or tcpSocket (port), and the timing
fields. Any other handler (exec, grpc) or key fails the render: the pod holds installation-wide credentials, so no
probe value may run a command in it or send the kubelet elsewhere. Other values (image, volumes, annotations) are
limited by the communication operator's value-key allow-list, not here.
Arguments: dict "name" <values key> "probe" <the probe map>.
*/}}
{{- define "octo-mesh.probe" -}}
{{- $name := .name -}}
{{- $probe := .probe | default dict -}}
{{- if not (kindIs "map" $probe) -}}
{{- fail (printf "%s must be a map" $name) -}}
{{- end -}}
{{- $timingFields := list "initialDelaySeconds" "periodSeconds" "timeoutSeconds" "successThreshold" "failureThreshold" -}}
{{- $handlerFields := list "httpGet" "tcpSocket" -}}
{{- range $key, $value := $probe -}}
{{- if and (not (has $key $timingFields)) (not (has $key $handlerFields)) -}}
{{- fail (printf "%s.%s is not allowed: a probe takes only httpGet (path, port, scheme) or tcpSocket (port) and the timing fields" $name $key) -}}
{{- end -}}
{{- end -}}
{{- $httpGet := $probe.httpGet -}}
{{- $tcpSocket := $probe.tcpSocket -}}
{{- if and $httpGet $tcpSocket -}}
{{- fail (printf "%s takes either httpGet or tcpSocket, not both" $name) -}}
{{- end -}}
{{- if not (or $httpGet $tcpSocket) -}}
{{- fail (printf "%s needs an httpGet or a tcpSocket handler" $name) -}}
{{- end -}}
{{- if $httpGet }}
{{- include "octo-mesh.probeHandlerKeys" (dict "name" (printf "%s.httpGet" $name) "handler" $httpGet "allowed" (list "path" "port" "scheme")) }}
{{- if and $httpGet.scheme (not (has $httpGet.scheme (list "HTTP" "HTTPS"))) -}}
{{- fail (printf "%s.httpGet.scheme must be HTTP or HTTPS" $name) -}}
{{- end }}
{{- $path := $httpGet.path | default "/" | toString -}}
{{- if not (regexMatch "^/[A-Za-z0-9._~/-]*$" $path) -}}
{{- fail (printf "%s.httpGet.path must be an absolute path of letters, digits and . _ ~ / -" $name) -}}
{{- end }}
httpGet:
  path: {{ $path }}
  port: {{ include "octo-mesh.probePort" (dict "name" (printf "%s.httpGet.port" $name) "port" $httpGet.port) }}
  {{- with $httpGet.scheme }}
  scheme: {{ . }}
  {{- end }}
{{- else }}
{{- include "octo-mesh.probeHandlerKeys" (dict "name" (printf "%s.tcpSocket" $name) "handler" $tcpSocket "allowed" (list "port")) }}
tcpSocket:
  port: {{ include "octo-mesh.probePort" (dict "name" (printf "%s.tcpSocket.port" $name) "port" $tcpSocket.port) }}
{{- end }}
{{- range $field := $timingFields }}
{{- $fieldValue := index $probe $field -}}
{{- if not (kindIs "invalid" $fieldValue) }}
{{- if not (or (kindIs "int" $fieldValue) (kindIs "int64" $fieldValue) (kindIs "float64" $fieldValue)) -}}
{{- fail (printf "%s.%s must be a number" $name $field) -}}
{{- end }}
{{ $field }}: {{ int $fieldValue }}
{{- end }}
{{- end }}
{{- end -}}

{{- define "octo-mesh.probeHandlerKeys" -}}
{{- if not (kindIs "map" .handler) -}}
{{- fail (printf "%s must be a map" .name) -}}
{{- end -}}
{{- $handlerName := .name -}}
{{- $allowed := .allowed -}}
{{- range $key, $value := .handler -}}
{{- if not (has $key $allowed) -}}
{{- fail (printf "%s.%s is not allowed (allowed: %s)" $handlerName $key (join ", " $allowed)) -}}
{{- end -}}
{{- end -}}
{{- end -}}

{{- define "octo-mesh.probePort" -}}
{{- $port := .port -}}
{{- if or (kindIs "int" $port) (kindIs "int64" $port) (kindIs "float64" $port) -}}
{{- int $port -}}
{{- else if and (kindIs "string" $port) (regexMatch "^[a-z]([-a-z0-9]{0,13}[a-z0-9])?$" $port) -}}
{{- $port -}}
{{- else -}}
{{- fail (printf "%s must be a port number or a port name" .name) -}}
{{- end -}}
{{- end -}}
