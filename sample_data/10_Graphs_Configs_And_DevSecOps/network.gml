graph [
  directed 1

  # Input layer
  node [ id 0 label "Input 1" ]
  node [ id 1 label "Input 2" ]
  node [ id 2 label "Input 3" ]

  # Hidden layer
  node [ id 3 label "Hidden 1" ]
  node [ id 4 label "Hidden 2" ]
  node [ id 5 label "Hidden 3" ]
  node [ id 6 label "Hidden 4" ]

  # Output layer
  node [ id 7 label "Output 1" ]
  node [ id 8 label "Output 2" ]

  # Input to hidden connections
  edge [ source 0 target 3 weight 0.85 ]
  edge [ source 0 target 4 weight 0.42 ]
  edge [ source 0 target 5 weight 0.73 ]
  edge [ source 0 target 6 weight 0.31 ]

  edge [ source 1 target 3 weight 0.65 ]
  edge [ source 1 target 4 weight 0.91 ]
  edge [ source 1 target 5 weight 0.28 ]
  edge [ source 1 target 6 weight 0.56 ]

  edge [ source 2 target 3 weight 0.39 ]
  edge [ source 2 target 4 weight 0.72 ]
  edge [ source 2 target 5 weight 0.88 ]
  edge [ source 2 target 6 weight 0.47 ]

  # Hidden to output connections
  edge [ source 3 target 7 weight 0.81 ]
  edge [ source 3 target 8 weight 0.34 ]

  edge [ source 4 target 7 weight 0.56 ]
  edge [ source 4 target 8 weight 0.92 ]

  edge [ source 5 target 7 weight 0.73 ]
  edge [ source 5 target 8 weight 0.48 ]

  edge [ source 6 target 7 weight 0.25 ]
  edge [ source 6 target 8 weight 0.87 ]
]