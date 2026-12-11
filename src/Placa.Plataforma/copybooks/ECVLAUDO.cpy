      * ECVLAUDO: a resposta da API da vistoria (ECV), do jeito que o
      * programa COBOL a recebe. No z/OS Connect, o API requester gera
      * este copybook a partir do OpenAPI da ECV, e converte o JSON
      * em bytes antes de devolver ao programa.
       01  ECV-LAUDO.
           05  ECV-PLACA                   PIC X(7).
           05  ECV-LAUDO-NUMERO            PIC X(12).
           05  ECV-APROVADO                PIC X(1).
           05  ECV-DATA                    PIC 9(8).
