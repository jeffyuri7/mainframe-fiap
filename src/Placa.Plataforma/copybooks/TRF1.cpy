      * TRF1: a transferencia de veiculo. Pede o laudo da vistoria
      * (a API da ECV, pelo API requester) e pergunta ao cadastro
      * nacional por mensagem (request-reply).
       01  TRF1-COMMAREA.
           05  TRF1-PEDIDO.
               10  TRF1-PLACA              PIC X(7).
               10  TRF1-CPF-COMPRADOR      PIC 9(11).
           05  TRF1-RESPOSTA.
               10  TRF1-RETORNO            PIC 9(2).
               10  TRF1-SITUACAO           PIC X(30).
               10  TRF1-PROTOCOLO          PIC X(12).
