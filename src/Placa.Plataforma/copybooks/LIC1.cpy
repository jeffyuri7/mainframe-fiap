      * LIC1: o licenciamento anual (o pico do ultimo dia da placa
      * final 1 chega a 10 vezes o normal).
       01  LIC1-COMMAREA.
           05  LIC1-PEDIDO.
               10  LIC1-PLACA              PIC X(7).
               10  LIC1-EXERCICIO          PIC 9(4).
           05  LIC1-RESPOSTA.
               10  LIC1-RETORNO            PIC 9(2).
               10  LIC1-PROTOCOLO          PIC X(12).
               10  LIC1-TAXA               PIC S9(5)V99 COMP-3.
